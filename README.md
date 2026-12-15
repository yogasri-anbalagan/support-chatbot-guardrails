# ParcelDesk Support Chatbot with Guardrails

A browser-based support chatbot for a fictional online store. It answers questions
about orders, deliveries, returns, and refunds from 30 help articles. Answers link
to their source article. The chatbot refuses private or off-topic requests and
offers a human handoff when it cannot resolve a support question.

## Stack

ASP.NET Core (.NET 10), Ollama, `all-minilm` for embeddings, and
`qwen2.5:1.5b` for selecting a supporting passage.

## Run in GitHub Codespaces

1. Install Ollama in the Codespace using the
   [Linux installation guide](https://docs.ollama.com/linux).
2. Run `ollama serve` in one terminal and leave it running.
3. In another terminal, download the models and start the app:

   ```bash
   ollama pull all-minilm
   ollama pull qwen2.5:1.5b
   dotnet run --project src/SupportChatbot --no-launch-profile -- --urls http://0.0.0.0:5082
   ```

4. In the Codespaces Ports tab, open port 5082 in the browser.

## How it works

The app splits Markdown articles into sections and embeds them on startup.
For eligible questions, it ranks sections by cosine similarity. Ollama selects a
supporting section, and the app returns the approved article text with a clickable
citation. Handoffs show a support summary in the demo. There is no live ticketing
integration, and the vector index is held in memory.

## Evaluation

Run this while the app is listening on port 5082:

```bash
python3 -u src/SupportChatbot/scripts/check_chat.py
```

| Test group | Final result |
|---|---:|
| Normal support questions | 20/20 |
| Tricky questions | 20/20 |
| Overall | 40/40 |

The initial run passed 38/40. It exposed a privacy rule that missed
“billing address” and an evidence gap for restocking-fee questions. After both
fixes, all 40 cases passed. The test suite checks response status and the expected
citation target or routing reason on this dataset.