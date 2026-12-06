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
| 3. Q&A with citations | done, tests green, smoke-tested on Gemini (see Known risks) |
| 4. Structured extraction (invoice → typed record) | next |
| 5. Evals, Dockerfile, public deploy, README GIF | todo |

Build has 0 warnings — keep it that way. Package versions are pinned; `Initial` migration is committed.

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
  Program.cs                 composition root: DbContext, auth, AI, ingestion, Q&A, Kestrel body limit,
                             auto-migrate in Development/Testing only, OpenAPI + Scalar in Development,
                             BadHttpRequestException keeps its 4xx status in the exception handler
  appsettings.json           Ai, Ingestion, Qa, Authentication sections (no secrets)
  appsettings.Development.json  local connection string, SDK request logging (System.ClientModel=Information)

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

  Questions/
    QuestionEndpoints.cs     POST /documents/ask; validation (400), requested ids must be owned (404) and Ready (409),
                             AiUnavailableException → 503; AskRequest/AskResponse/CitationResponse DTOs
    QuestionAnswering.cs     QaOptions (TopK, TimeoutSeconds); embed question → one SQL query (owner + Ready filter,
                             ORDER BY cosine distance, LIMIT k) → chat → map [n] to sources; skips AI calls when
                             the user has no ready documents; provider errors/timeouts → AiUnavailableException
    AnswerPrompt.cs          system prompt, <source id/file/page> blocks, [n] parser (drops unknown numbers), excerpt

  Ai/
    AiSetup.cs               AiOptions (incl. TimeoutSeconds per HTTP attempt); one OpenAIClient against any
                             OpenAI-compatible endpoint, SDK logging wired to ILoggerFactory;
                             registers IEmbeddingGenerator<string, Embedding<float>> and IChatClient

tests/DocIntel.Api.Tests/    xUnit v3 (OutputType=Exe)
  Infrastructure/
    DocIntelApiFactory.cs    WebApplicationFactory + Testcontainers pgvector; env "Testing";
                             fakes embeddings and chat (ChatClient property); CreateSignedInClientAsync(user)
    FakeEmbeddingGenerator.cs  deterministic unit vectors from SHA-256 of the text (equal text → equal vector)
    FakeChatClient.cs        scripted Reply / Failure / Hang; records every prompt
    ApiClientExtensions.cs   UploadAsync, UploadReadyAsync, WaitForFinalStatusAsync
    TestPdf.cs               builds real PDFs in memory (PdfPig writer)
  TextChunkerTests.cs        chunking rules
  DocumentsApiTests.cs       ingestion end-to-end, idempotent upload, PDF validation, user isolation, 401
  AuthApiTests.cs            logout returns 204 and ends the session
  QuestionsApiTests.cs       page citation, invented [n] dropped, no AI call without documents, isolation,
                             documentIds filter, 503 on provider failure and on stuck provider, 400, 401
  AnswerPromptTests.cs       [n] parsing, source-tag injection, excerpt cut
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
11. **Citations come from the database.** The model sees only source numbers; documentId, fileName and pageNumber
    in a response are looked up from `[n]`. Never parse page numbers or file names out of model text.
12. **Document text is untrusted.** It goes into the prompt inside `<source>` tags and is never treated as
    instructions; a document must not be able to close its own tag.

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

## Next: stage 4 — structured extraction (implementation notes)

- `POST /documents/{id}/extract/invoice` → typed `InvoiceData` record (number, dates, parties, line items, totals,
  currency) via `IChatClient.GetResponseAsync<T>`; owner-scoped, 404/409 like Q&A.
- Feed the whole document text (pages joined with page markers) if it fits, otherwise the top chunks for
  invoice-like queries. Decide and document the size limit.
- Validate the result server-side (totals = sum of lines ± rounding, required fields, ISO dates) and return
  validation warnings instead of trusting the model. Reuse the deadline/503 handling from Q&A.
- Tests with a fake chat client returning JSON; one malformed-JSON case.

## Known risks / unverified

- Verified 2026-12-06: Gemini `gemini-embedding-001` honours `dimensions=768`; a real question returned a correct
  answer with a page-2 citation.
- Observed 2026-12-06: after the first successful call, Gemini `chat/completions` stopped responding at all
  (no status code, embeddings still 200 in 0.5 s). The API now returns 503 after `Qa:TimeoutSeconds`. Root cause
  not known (free-tier throttling or the chosen model) — try another `Ai:ChatModel` if it repeats.
- Retrieval with HNSW + owner filter: pgvector filters after the index scan, so with many users a query can return
  fewer than k chunks. Fine for a demo; for real multi-tenant load enable `hnsw.iterative_scan` (pgvector ≥ 0.8).
- No relevance threshold on cosine distance: weak matches still reach the model, which is told to say "not found".
- Gemini structured output through the OpenAI-compatible layer has had schema-adherence issues — validate the
  typed result in stage 4 instead of trusting it.
- Gemini free tier may use submitted data to improve Google's products: demo with public PDFs only.

## Working agreement

- Ask before destructive or irreversible actions (deleting files, dropping data, force-push, rewriting migrations
  that were already applied).
- Stay within the requested scope; flag architectural concerns instead of silently refactoring.
- Do not claim a build or test passed without running it.
