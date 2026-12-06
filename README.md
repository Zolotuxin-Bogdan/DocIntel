# DocIntel — Document Intelligence API (.NET 10)

Upload PDFs, then ask questions about them with page-level citations and extract structured data —
an ASP.NET Core backend built on provider-agnostic AI abstractions (`Microsoft.Extensions.AI`).

> **Status:** stages 1–2 of 5 are implemented (auth, upload, background ingestion into pgvector).
> See [Roadmap](#roadmap).

## Architecture

```
Client ──► ASP.NET Core minimal API ──► PostgreSQL + pgvector
   │        ├─ /auth       Google / Microsoft OAuth → cookie
   │        ├─ /documents  upload, list, status, delete
   │        └─ IngestionQueue (Channel) ──► IngestionWorker (BackgroundService)
   │                                         PDF → pages → chunks → embeddings
   │                                                         │
   └────────────────────────────────────────────  IEmbeddingGenerator / IChatClient
                                                  (Gemini, OpenAI, Ollama… via config)
```

Key decisions:

| Decision | Why |
|---|---|
| One API project, feature folders | A demo-sized service; layers would add ceremony without isolating anything real |
| `Microsoft.Extensions.AI` over an OpenAI-compatible endpoint | Switching Gemini ↔ OpenAI ↔ Ollama is configuration, not code |
| pgvector in the same Postgres via EF Core | One dependency; owner filtering and vector search in one query and one transaction |
| `Channel` + `BackgroundService`, no Hangfire | The database is the source of truth (`Status = Pending`); unfinished work is re-queued on startup |
| Chunks never cross pages | Every answer can cite exactly one page |
| Embedding size is a code constant (768) | The `vector(768)` column and HNSW index come from the migration; changing it requires re-embedding |
| Upload is idempotent (SHA-256 per owner) | Re-uploading a file does not cost another round of embeddings |

## Run locally

Prerequisites: .NET 10 SDK, Docker.

```bash
# 1. Database
docker compose up -d

# 2. Restore and create the initial migration (not committed yet — generated on your machine)
dotnet tool restore
dotnet restore
dotnet ef migrations add Initial --project src/DocIntel.Api --output-dir Data/Migrations

# 3. AI provider (free Gemini API key: https://aistudio.google.com → Get API key)
cd src/DocIntel.Api
dotnet user-secrets set "Ai:ApiKey" "<your Gemini API key>"
dotnet user-secrets set "Ai:ChatModel" "<a current Flash model id from AI Studio>"
# Ai:EmbeddingModel defaults to gemini-embedding-001 — check the id is still current in the Gemini docs.

# 4. Run → opens https://localhost:7180/scalar/v1
dotnet run
```

Try it in Scalar:
1. `POST /auth/dev-login?user=me` — local-only login, no OAuth setup needed (not mapped in Production).
2. `POST /documents` with a PDF in the `file` form field → `202 Accepted`.
3. `GET /documents/{id}` until `status` is `Ready`.

### Optional: real OAuth

Register an app and set the secrets:

| Provider | Console | Redirect URI |
|---|---|---|
| Google | Google Cloud Console → APIs & Services → Credentials | `https://localhost:7180/signin-google` |
| Microsoft | Microsoft Entra admin center → App registrations | `https://localhost:7180/signin-microsoft` |

```bash
dotnet user-secrets set "Authentication:Google:ClientId" "..."
dotnet user-secrets set "Authentication:Google:ClientSecret" "..."
```

Then open `https://localhost:7180/auth/login/google`. Providers without a ClientId are simply not registered.

### Switching providers

| Provider | `Ai:Endpoint` | Notes |
|---|---|---|
| Gemini | `https://generativelanguage.googleapis.com/v1beta/openai/` | Free tier; on the free tier your data may be used to improve Google's products — do not upload confidential documents |
| OpenAI | `https://api.openai.com/v1/` | `text-embedding-3-small` supports custom dimensions |
| Ollama | `http://localhost:11434/v1/` | Any key works; pick an embedding model that outputs 768 dimensions (e.g. `nomic-embed-text`) |

## Tests

```bash
dotnet test   # Docker must be running: integration tests start pgvector in Testcontainers
```

- `TextChunkerTests` — chunking rules (page boundaries, sentence-aware cuts, termination on text without spaces).
- `DocumentsApiTests` — real API + real Postgres; only the embedding provider is faked (deterministic vectors),
  so tests are free and offline. Covers ingestion, idempotent upload, PDF validation, per-user isolation, 401 behaviour.

## Roadmap

- [x] **1. Skeleton** — OAuth (Google, Microsoft) + dev login, Postgres + pgvector, upload/list/get/delete
- [x] **2. Ingestion** — PDF text per page → chunks → embeddings → HNSW index, crash-safe re-queue
- [ ] **3. Q&A with citations** — `POST /documents/ask`: embed question → cosine search scoped to owner
      (`CosineDistance` from Pgvector.EntityFrameworkCore) → `IChatClient` with numbered sources → answer + page citations
- [ ] **4. Structured extraction** — `POST /documents/{id}/extract/invoice` → typed record via `GetResponseAsync<T>`, validated
- [ ] **5. Quality & delivery** — `Microsoft.Extensions.AI.Evaluation` evals for answer groundedness, Dockerfile,
      public demo deployment, README GIF

## Known limitations

- Scanned PDFs (images only) fail with a clear message — OCR is out of scope.
- The embedding provider must honour the requested 768 dimensions. If it does not, ingestion fails loudly
  rather than writing vectors the index cannot use.
- File bytes are stored in Postgres; fine for the 10 MB limit, move to blob storage before raising it.
- Package versions for third-party libraries float in `Directory.Packages.props` until the first restore — pin them.
