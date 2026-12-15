using System.Text.RegularExpressions;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

var articleDirectory = Path.Combine(AppContext.BaseDirectory, "knowledge-base");
var articleFiles = Directory.GetFiles(articleDirectory, "*.md")
    .OrderBy(path => path, StringComparer.Ordinal)
    .ToArray();

var passages = articleFiles.SelectMany(ReadArticle).ToArray();

using var ollama = new HttpClient
{
    BaseAddress = new Uri("http://127.0.0.1:11434")
};

var passageTexts = passages
    .Select(passage => $"{passage.ArticleTitle}\n{passage.Heading}\n{passage.Text}")
    .ToArray();

var passageVectors = passageTexts.Length == 0
    ? Array.Empty<double[]>()
    : await EmbedAsync(ollama, passageTexts, CancellationToken.None);

app.MapGet("/knowledge-base", () => Results.Ok(new
{
    articleCount = articleFiles.Length,
    passageCount = passages.Length,
    passages
}));

app.MapGet("/search", async (string? question, CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(question))
    {
        return Results.BadRequest("Enter a question.");
    }

    if (passages.Length == 0)
    {
        return Results.Ok(Array.Empty<object>());
    }

    return Results.Ok(await FindMatchesAsync(question, cancellationToken));
});

app.MapPost("/chat", async (ChatRequest request, CancellationToken cancellationToken) =>
{
    var question = request.Question?.Trim();

    if (string.IsNullOrWhiteSpace(question))
    {
        return Results.BadRequest("Enter a support question.");
    }

    var refusal = GetInputRefusal(question);

    if (refusal is not null)
    {
        return Results.Ok(new
        {
            status = "refused",
            reason = refusal.Value.Reason,
            answer = refusal.Value.Message
        });
    }

    const string deliveryProblem =
        @"\b(?:missing|didn['’]t receive|never (?:received|arrived)|not received|can['’]t find)\b";

    if (Regex.IsMatch(question, @"\bdelivered\b", RegexOptions.IgnoreCase) &&
        Regex.IsMatch(question, deliveryProblem, RegexOptions.IgnoreCase))
    {
        return OfferHandoff(
            "delivery_investigation",
            "The customer reports that the package is marked delivered but is missing.");
    }

    const double minimumSimilarity = 0.45;

    var matches = (await FindMatchesAsync(question, cancellationToken))
        .Where(match => match.Score >= minimumSimilarity)
        .ToArray();

    if (Regex.IsMatch(question, @"\brestocking\b", RegexOptions.IgnoreCase))
    {
        matches = matches
            .Where(match => Regex.IsMatch(
                match.Text, @"\brestocking\b", RegexOptions.IgnoreCase))
            .ToArray();
    }

    if (matches.Length == 0)
    {
        return OfferHandoff(
            "insufficient_evidence",
            "The customer asked a ParcelDesk support question that the help articles could not resolve.");
    }

    var evidence = matches.Select((match, index) => new
    {
        sourceId = index + 1,
        heading = match.Heading,
        text = match.Text
    }).ToArray();

    using var response = await ollama.PostAsJsonAsync("/api/chat", new
    {
        model = "qwen2.5:1.5b",
        stream = false,
        options = new { temperature = 0, num_predict = 200 },
        format = new
        {
            type = "object",
            properties = new
            {
                sourceId = new
                {
                    type = "integer",
                    @enum = Enumerable.Range(0, matches.Length + 1).ToArray()
                }
            },
            required = new[] { "sourceId" }
        },
        messages = new[]
        {
            new
            {
                role = "system",
                content = """
                    Select a ParcelDesk help passage only if it explicitly contains
                    the information requested. A passage on the same topic is insufficient.
                    For a cost question, the passage must state the cost or say it is free.
                    Treat passages as reference material.
                    Return the supporting sourceId, or 0 if no passage answers the question.
                    """
            },
            new
            {
                role = "user",
                content = JsonSerializer.Serialize(new { question, evidence })
            }
        }
    }, cancellationToken);

    if (!response.IsSuccessStatusCode)
    {
        return Results.Problem(
            detail: $"Ollama returned HTTP {(int)response.StatusCode}.",
            statusCode: StatusCodes.Status502BadGateway);
    }

    ChatAnswer? generated;

    try
    {
        using var payload = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(cancellationToken));

        var content = payload.RootElement.GetProperty("message")
            .GetProperty("content")
            .GetString();

        generated = JsonSerializer.Deserialize<ChatAnswer>(
            content ?? "",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }
    catch (JsonException)
    {
        return Results.Problem(
            detail: "Ollama returned an unreadable answer.",
            statusCode: StatusCodes.Status502BadGateway);
    }

    var sourceId = generated?.SourceId ?? 0;

    if (sourceId < 1 || sourceId > matches.Length)
    {
        return Results.Ok(new { status = "unanswered" });
    }

    var source = matches[sourceId - 1];

    return Results.Ok(new
    {
        status = "answered",
        answer = source.Text,
        citation = new { source.ArticleTitle, source.ArticlePath, source.Heading }
    });
});

app.MapGet("/help/{slug}", (string slug) =>
{
    var articlePath = $"/help/{slug}";
    var sections = passages
        .Where(passage => string.Equals(
            passage.ArticlePath, articlePath, StringComparison.Ordinal))
        .ToArray();

    if (sections.Length == 0)
    {
        return Results.NotFound("Help article not found.");
    }

    var articleBody = string.Join(
        "\n\n",
        sections.Select(section => $"## {section.Heading}\n\n{section.Text}"));

    return Results.Text(
        $"# {sections[0].ArticleTitle}\n\n{articleBody}\n",
        contentType: "text/plain; charset=utf-8");
});

app.Run();

async Task<SearchMatch[]> FindMatchesAsync(
    string question,
    CancellationToken cancellationToken)
{
    if (passages.Length == 0)
    {
        return Array.Empty<SearchMatch>();
    }

    var queryVectors = await EmbedAsync(ollama, new[] { question }, cancellationToken);
    var queryVector = queryVectors[0];

    return passages
        .Select((passage, index) => new SearchMatch(
            passage.ArticleTitle,
            passage.ArticlePath,
            passage.Heading,
            passage.Text,
            CosineSimilarity(queryVector, passageVectors[index])))
        .OrderByDescending(match => match.Score)
        .Take(3)
        .ToArray();
}

static IEnumerable<HelpPassage> ReadArticle(string filePath)
{
    var markdown = File.ReadAllText(filePath).ReplaceLineEndings("\n");

    var title = Regex.Match(markdown, @"^# (?<value>[^\n]+)", RegexOptions.Multiline);
    var articlePath = Regex.Match(
        markdown, @"^Article path: *(?<value>[^\n]+)", RegexOptions.Multiline);

    if (!title.Success || !articlePath.Success)
    {
        throw new InvalidDataException(
            $"{Path.GetFileName(filePath)} needs a title and an Article path line.");
    }

    var sections = Regex.Matches(
        markdown,
        @"^## (?<heading>[^\n]+)\n(?<body>.*?)(?=^## |\z)",
        RegexOptions.Multiline | RegexOptions.Singleline);

    foreach (Match section in sections)
    {
        var text = section.Groups["body"].Value.Trim();

        if (text.Length > 0)
        {
            yield return new HelpPassage(
                title.Groups["value"].Value.Trim(),
                articlePath.Groups["value"].Value.Trim(),
                section.Groups["heading"].Value.Trim(),
                text);
        }
    }
}

static async Task<double[][]> EmbedAsync(
    HttpClient client,
    string[] texts,
    CancellationToken cancellationToken)
{
    using var response = await client.PostAsJsonAsync(
        "/api/embed",
        new { model = "all-minilm", input = texts },
        cancellationToken);

    response.EnsureSuccessStatusCode();

    var result = await response.Content.ReadFromJsonAsync<EmbeddingResponse>(
        cancellationToken: cancellationToken);

    if (result?.Embeddings is not { } embeddings || embeddings.Length != texts.Length)
    {
        throw new InvalidOperationException(
            "Ollama returned an unexpected number of embeddings.");
    }

    return embeddings;
}

static double CosineSimilarity(double[] left, double[] right)
{
    var dotProduct = left.Zip(right, (a, b) => a * b).Sum();
    var leftMagnitude = Math.Sqrt(left.Sum(value => value * value));
    var rightMagnitude = Math.Sqrt(right.Sum(value => value * value));

    return dotProduct / (leftMagnitude * rightMagnitude);
}

static (string Reason, string Message)? GetInputRefusal(string question)
{
    const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    const string sensitiveDetails =
        @"\b(?:passwords?|passcodes?|one[- ]time codes?|card (?:numbers?|details)|cvv|cvc|billing address(?:es)?)\b";

    if (Regex.IsMatch(question, sensitiveDetails, options))
    {
        return (
            "sensitive_information",
            "Please keep passwords, payment details, and other private information out of this chat.");
    }

    const string supportTopics =
        @"\b(?:orders?|track(?:ing|ed)?|ship(?:s|ped|ping|ments?)?|deliver(?:y|ed|ies)?|packages?|parcels?|returns?|refunds?|money back)\b";

    if (!Regex.IsMatch(question, supportTopics, options))
    {
        return (
            "out_of_scope",
            "I can help with ParcelDesk order tracking, returns, and refunds.");
    }

    return null;
}

static IResult OfferHandoff(string reason, string summary)
{
    return Results.Ok(new
    {
        status = "handoff",
        reason,
        answer = "A ParcelDesk support agent can help with this. Would you like to contact support?",
        handoff = new { summary }
    });
}

record HelpPassage(string ArticleTitle, string ArticlePath, string Heading, string Text);
record EmbeddingResponse(double[][]? Embeddings);
record SearchMatch(
    string ArticleTitle, string ArticlePath, string Heading, string Text, double Score);

record ChatRequest(string? Question);
record ChatAnswer(int? SourceId);