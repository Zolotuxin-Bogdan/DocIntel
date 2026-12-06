# CLAUDE.md — DocIntel

Context for AI coding assistants working in this repository.

## What this is

**DocIntel** — a Document Intelligence API on .NET 10. Users upload PDFs, then (planned) ask questions with
page-level citations and extract structured data. It is a **portfolio project for Upwork**: code quality,
tests and the README are part of the deliverable, so keep them clean and honest.

Owner: senior .NET backend developer. Communicate in **Ukrainian**, keep technical terms in English.
Be concise and structured; challenge weak decisions instead of agreeing.

## Status

| Stage | State |
|---|---|
| 1. Skeleton: OAuth + dev login, Postgres + pgvector, document CRUD | done, builds clean, tests green |
| 2. Ingestion: PDF → pages → chunks → embeddings → HNSW index | done, builds clean, tests green |
| 3. Q&A with citations | next — owner writes it, assistant reviews |
| 4. Structured extraction (invoice → typed record) | todo |
| 5. Evals, Dockerfile, public deploy, README GIF | todo |

Build has 0 warnings — keep it that way. Package versions are pinned; `Initial` migration is committed.
Not yet verified by hand: a real run against Gemini (only the fake embedding generator is exercised by tests).

## Commands

```bash
docker compose up -d                                   # Postgres 17 + pgvector on localhost:5432
dotnet tool restore                                    # dotnet-ef
dotnet build
dotnet ef migrations add <Name> --project src/DocIntel.Api --output-dir Data/Migrations
dotnet run --project src/DocIntel.Api                  # https://localhost:7180/scalar/v1
dotnet test                                            # needs Docker (Testcontainers)
```

Secrets go to user-secrets (`UserSecretsId=docintel-api`), never to appsettings or git:

```bash
cd src/DocIntel.Api
dotnet user-secrets set "Ai:ApiKey" "<key>"
dotnet user-secrets set "Ai:ChatModel" "<model id>"
dotnet user-secrets set "Authentication:Google:ClientId" "..."      # optional
dotnet user-secrets set "Authentication:Google:ClientSecret" "..."  # optional
```

The app fails on start if `Ai:*` options are missing (`ValidateOnStart`) — that is intended.

## Map of the code

```
DocIntel.slnx
Directory.Build.props        net10.0, nullable, implicit usings for all projects
Directory.Packages.props     central package versions, pinned (.NET 10 LTS line; no major upgrades without a decision)
nuget.config                 nuget.org only (<clear/>), so machine-level private feeds never break restore
global.json                  SDK 10.0.100, rollForward latestFeature
docker-compose.yml           local Postgres only (dev credentials)
.config/dotnet-tools.json    dotnet-ef

src/DocIntel.Api/
  Program.cs                 composition root: DbContext, auth, AI, ingestion, Kestrel body limit,
                             auto-migrate in Development/Testing only, OpenAPI + Scalar in Development
  appsettings.json           Ai, Ingestion, Authentication sections (no secrets)
  appsettings.Development.json  local connection string

  Data/
    Entities.cs              AppUser, Document, DocumentStatus, DocumentContent, DocumentChunk
                             DocumentChunk.EmbeddingDimensions = 768 (compile-time constant, see Invariants)
    AppDbContext.cs          EF model: unique (OwnerId, ContentHash), HNSW cosine index, cascades;
                             IsUniqueViolation() helper for Postgres 23505
    Migrations/              Initial (vector extension, vector(768), HNSW)

  Auth/
    AuthSetup.cs             cookie auth (SameSite=Lax, Secure, 401/403 instead of redirects),
                             optional Google / Microsoft OAuth, user provisioning on first login,
                             ClaimsPrincipal.GetUserId() reading the "app_user_id" claim
    AuthEndpoints.cs         GET /auth/login/{google|microsoft}, POST /auth/logout, GET /auth/me,
                             POST /auth/dev-login?user= (Development/Testing only)
    UserService.cs           GetOrCreateAsync with race handling on unique violation

  Documents/
    DocumentEndpoints.cs     POST /documents (multipart "file"), GET /documents, GET /documents/{id},
                             DELETE /documents/{id}; DocumentResponse DTO

  Ingestion/
    IngestionSetup.cs        IngestionOptions (+ validation), IngestionQueue (unbounded Channel<Guid>), DI
    IngestionWorker.cs       BackgroundService: re-queues Pending/Processing on start, processes sequentially
    DocumentProcessor.cs     one document: extract → chunk → embed in batches → save chunks + Ready atomically;
                             failures → Status=Failed with a user-safe message
    PdfTextExtractor.cs      PdfPig, text per page (ContentOrderTextExtractor); IngestionException
    TextChunker.cs           page-aware chunking with overlap, prefers line/sentence breaks

  Ai/
    AiSetup.cs               AiOptions; one OpenAIClient against any OpenAI-compatible endpoint;
                             registers IEmbeddingGenerator<string, Embedding<float>> and IChatClient

tests/DocIntel.Api.Tests/    xUnit v3 (OutputType=Exe)
  Infrastructure/
    DocIntelApiFactory.cs    WebApplicationFactory + Testcontainers pgvector; env "Testing";
                             fakes only the embedding generator; CreateSignedInClientAsync(user)
    FakeEmbeddingGenerator.cs  deterministic unit vectors from SHA-256 of the text
    TestPdf.cs               builds real PDFs in memory (PdfPig writer)
  TextChunkerTests.cs        chunking rules
  DocumentsApiTests.cs       ingestion end-to-end, idempotent upload, PDF validation, user isolation, 401
  AuthApiTests.cs            logout returns 204 and ends the session
```

## Invariants — do not break without a deliberate decision

1. **Owner scoping.** Every query on documents/chunks filters by `OwnerId == user.GetUserId()`.
   Someone else's document returns **404**, never 403 (no existence probing).
2. **Embedding size is a constant.** `DocumentChunk.EmbeddingDimensions` defines the `vector(768)` column and
   the HNSW index. Changing it = new migration + re-embedding everything. Never make it a config value.
3. **Chunks never cross pages.** Citations rely on `DocumentChunk.PageNumber` being a single page.
4. **Atomic Ready.** Chunks and `Status = Ready` are saved in one `SaveChangesAsync`.
5. **Re-runs are idempotent.** Processing deletes existing chunks of the document first.
6. **User-facing errors.** Only `IngestionException` messages reach `Document.Error`; everything else becomes a
   generic message, details go to logs.
7. **CSRF.** Auth cookie is `SameSite=Lax`; that is why upload uses `DisableAntiforgery()`. Do not switch the
   cookie to `SameSite=None` without adding antiforgery.
8. **Migrations.** Auto-migrate only in Development/Testing. Production uses `dotnet ef migrations bundle`.
9. **Dev login** must never be mapped outside Development/Testing.
10. **Secrets** never in code, appsettings, logs or commits.

## Conventions

- **KISS over SOLID.** One API project with feature folders. No repositories over EF, no MediatR, no
  interfaces with a single implementation unless a test needs the seam.
- Minimal APIs, endpoint groups per feature, handlers as private static methods.
  A handler whose only parameter is `HttpContext` binds as `RequestDelegate` and drops its `IResult` —
  map it as `(Delegate)Handler` (ASP0016).
- Errors → `Results.Problem(...)` (ProblemDetails) with a correct status code.
- Every async method takes and passes `CancellationToken`.
- Comments explain **why** (business rules, trade-offs), never what the code does.
- Options classes with DataAnnotations + `ValidateOnStart`.
- Tests: real Postgres via Testcontainers; fake only external paid services (LLM/embeddings).
  Name tests as behaviour sentences (`Same_file_uploaded_twice_returns_the_existing_document`).
- Keep the README accurate: it is what Upwork clients read first.

## Next: stage 3 — Q&A with citations (implementation notes)

- Endpoint `POST /documents/ask` `{ question, documentIds? }` → `{ answer, citations: [{ documentId, fileName, pageNumber, quote }] }`.
- Embed the question with the same generator and `Dimensions = DocumentChunk.EmbeddingDimensions`.
- Retrieve top-k chunks: `OrderBy(c => c.Embedding.CosineDistance(queryVector))` (Pgvector.EntityFrameworkCore),
  joined to documents filtered by owner and `Status == Ready`. Start with k = 6–8.
- Prompt the `IChatClient` with numbered sources `[1] (file, page) text…`; instruct it to answer only from sources,
  cite as `[n]`, and say "not found in the documents" otherwise. Map `[n]` back to chunks server-side —
  never trust model-generated page numbers.
- Add an integration test with a fake `IChatClient`, and later evals (stage 5) with real models.

## Known risks / unverified

- Gemini via its OpenAI-compatible endpoint may ignore the `dimensions` parameter; ingestion then fails with an
  explicit error. Fallbacks: OpenAI `text-embedding-3-small`, or Ollama with a 768-dim model.
- Gemini structured output through the OpenAI-compatible layer has had schema-adherence issues — validate the
  typed result in stage 4 instead of trusting it.
- Gemini free tier may use submitted data to improve Google's products: demo with public PDFs only.

## Working agreement

- Ask before destructive or irreversible actions (deleting files, dropping data, force-push, rewriting migrations
  that were already applied).
- Stay within the requested scope; flag architectural concerns instead of silently refactoring.
- Do not claim a build or test passed without running it.
