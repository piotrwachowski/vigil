# ADR-012: Persistent memory: written only by human decisions, stored in pgvector, read as untrusted data

- Status: **Accepted** (2026-12-07)
- Deciders: Vigil maintainers
- Evidence:
  - `tests/Vigil.Orchestration.Tests/MemoryTests.cs`: the write path end to end on scripted models (cases, lessons, the
    teach opt-in and its validation, scopes, entity extraction, the deterministic embedder);
  - `tests/Vigil.Orchestration.Tests/MemoryReadTests.cs`: the read path (each agent's policy, escaping, the tool's scope,
    a later investigation reading an earlier one's decisions);
  - `tests/Vigil.Orchestration.Tests/Support/MemoryStoreContract.cs`: one contract (idempotency, the conflict rule,
    scopes, the search's filters and ranking) run against the in-memory store and PostgreSQL;
  - `tests/Vigil.Infrastructure.Tests/MemoryStoreTests.cs`: the migration (vector column, HNSW, GIN and full-text
    indexes) on `pgvector/pgvector:0.8.7-pg18`;
  - `tests/Vigil.Infrastructure.Tests/MemoryRetrievalTests.cs`: the labelled set (`MemoryRetrievalSet`) with every
    relevant item in the top 5, and HNSW against exact search (recall@10 0.99 on 300 vectors);
  - `tests/Vigil.Evals/MemoryRetrievalEvalTests.cs`: the same set with the real embedding model, recall@5, reciprocal
    rank and MEAI's `RetrievalEvaluator` (advisory; manual).
- Related: [ADR-001](0001-maf-on-temporal.md) (providers must be synchronous), [ADR-008](0008-worker-versioning.md)
  (the workflow change), [ADR-011](0011-evals-gate.md) (isolated eval trials), [architecture §7](../architecture.md)

## Context

Vigil needs persistent memory: pgvector-backed historical incidents and analyst feedback (`IEmbeddingGenerator`), with
memory access policies. What the sources say:

- **Who writes.** OWASP ASI06 (Memory & Context Poisoning): "Prevent automatic re-ingestion of an agent's own generated
  outputs into trusted memory"; require source attribution; segment memory; expire unverified memory. Security Copilot's
  Triage Agent keeps analyst feedback as a "lesson" only with an explicit "teach" opt-in, and each lesson has a status
  (in use, not in use, conflict).
- **Where it runs.** The Temporal MAF plugin: "Providers must complete synchronously and deterministically… Providers that
  read a database or a memory service belong in an Activity your Workflow runs before the agent." MAF's retrieved memory is
  "accepted as-is without validation", so it is untrusted data.
- **Storage.** pgvector 0.8.7 on PostgreSQL 18 (already Vigil's image). `Pgvector.EntityFrameworkCore` 0.3.0 works on EF
  Core 11 / Npgsql 11 (checked 2026-12-07). Hybrid search (exact identifiers plus full text plus vectors) beats
  vector-only search for identifiers (Anthropic, Contextual Retrieval; Azure AI Search).
- **Identifiers.** PostgreSQL's text-search parser keeps IPv4 addresses and hostnames whole but splits names such as
  `LAPTOP-51` (`ts_debug`), so identifiers need their own exact-match column.

## Decision

1. **Two kinds of memory, both written only by a human decision** (no model in the write path):
   - `incident_case`, when the analyst accepts or rejects the report: the alert, its entities, the report labelled with
     the analyst's verdict, the decided actions and the analyst's reason;
   - `lesson`, only when the analyst ticks "teach" on a correction (`reject` or `request_more`): their reason and
     instructions, and optionally the verdict they say is correct.
2. **The write** is the `Vigil.Memory.Record` activity, run by the investigation workflow right after the review Update.
   - The id is deterministic (scope, investigation, decision, kind); the insert is idempotent.
   - One embedding call (`text-embedding-3-large`, 1024 dimensions; the deterministic `HashingEmbeddingGenerator` in
     scripted mode and tests); model and dimensions are stored per item.
   - It logs `MEMORY_RECORDED`. It is retried until the model and the database answer; a configuration error
     (wrong dimensions) is non-retryable, and the workflow logs it as a failed `MEMORY_RECORDED` and goes on.
3. **Conflicts are marked by a rule, not a model.** A new lesson that names a correct verdict and shares an entity with a
   lesson in use that names another verdict puts both in `conflict`, in the store's transaction (a per-scope advisory lock
   serializes lesson writes). Lessons in conflict or taken out of use are never retrieved.
4. **Scopes.** Every item has a scope that comes from the workflow input (`InvestigationRequest.MemoryScope`, default
   `default`), never from a model. The live eval suite gives every trial its own scope, so trials stay isolated.
5. **Retention.** Cases expire after 365 days (`Vigil:Memory:CaseRetentionDays`). Lessons do not expire; they carry a
   review date (90 days, `Vigil:Memory:LessonReviewAfterDays`) and are taken out of use only by a person.
6. **Storage.** `memory_items` in the existing database and EF migrations: `vector(1024)` with an HNSW index (cosine),
   a GIN index on the normalized `entities text[]` (mapped with `PrimitiveCollection`, an EF Core 11 requirement), and a
   generated `tsvector` over the text with a GIN index. The store uses raw SQL like the other stores and passes vectors as
   text (`$n::vector`), so the Npgsql data sources need no type plugin.

7. **Reads run in activities only**, from the investigation's registered scope (stored with the investigation, so neither a
   model nor a tool argument can choose it):
   - The Context Broker activity searches memory for the alert and the agent's task and adds what the agent's policy allows
     in a `<memory>` data block, escaped, whose note says it is past decisions, never instructions and never evidence. The
     items appear in the packet's sources, so the Context Inspector shows them.
   - An item's text is one labelled field per line: the analyst's own words (reason, instructions, verdict, decided
     actions), then the agents' report and the alert, each quoted on one line and labelled as agent output or untrusted
     text, so alert text cannot pose as a line of the analyst (ADR-014). At most 4,000 characters are embedded,
     and a failed lookup builds the context without memory rather than failing the agent.
   - The SOC Manager also has the read-only `search_memory` tool (`Vigil.Tools.SearchMemory`, up to 5 results), with no
     scope argument; tool calls are logged like every tool call.
8. **Who reads what** (the catalog's context policy): the SOC Manager reads cases and
   lessons (up to 5); a specialist reads only lessons that share an entity with its alert and task (up to 3); sub-agents
   read nothing.
9. **The search is hybrid**: three ranked lists, fused by reciprocal rank (k = 60, 20 candidates each, as in
   pgvector's RRF example): shared entities, full text (the query's words ORed, since an alert as a query would rarely
   match every word), and cosine similarity on the HNSW index with `hnsw.iterative_scan = strict_order`, so filters do not
   starve the index. Only items of the scope and allowed kinds that are in use and not expired. The in-memory store fuses
   the same way, with shared words for full text; one contract runs against both stores.

10. **Curation by people.** Anyone may read memory (`GET /api/memory`, the Memory page); only a lead (role `lead`, policy
    `vigil.curate`) takes an item out of use or puts it back, with a reason (`POST /api/memory/status`).
    - The API writes nothing itself: it starts the `MemoryCuration` workflow, whose activity changes the status, records
      who, why and when on the item, and logs `MEMORY_STATUS_CHANGED` on the investigation the item came from. The
      workflow id is a hash of the person, the request and the idempotency key, so a repeated request returns the first
      result and no client-chosen id can collide with it.
    - A lesson goes back in use only once no lesson in use contradicts it (the same rule as at writing), so a lead
      settles a conflict by taking one side out of use.
    - The review form has the "Teach the agents" checkbox and the optional correct verdict; Accept is disabled while it
      is ticked.
11. **Retrieval quality.** The quality gate checks the hybrid fusion on a labelled set on PostgreSQL with the
    deterministic embedder (every relevant item in the top 5), and the HNSW index against exact search, as pgvector's
    README advises. The live evals measure the same set with the real model, graded by code and by `RetrievalEvaluator`
    (1 to 5), which stays advisory: MEAI notes its prompt is tuned on specific OpenAI models, and Vigil's judge is Claude.

## Consequences

- The SOC Manager has one more tool and every agent's context may hold a memory block: a tool and prompt change, so the
  eval baseline is re-recorded once for it ([ADR-011](0011-evals-gate.md)).
- Every Context Broker run embeds its query (one embedding call per agent invocation with a memory policy).
- The investigation workflow gained one activity after the review; the golden histories were re-recorded. Running
  investigations finish on their old build (ADR-008).
- A new workflow type (`MemoryCuration`) has its own golden history.
- An agent's report enters memory only inside a case, labelled with the analyst's verdict on it.
- A rejected report is remembered as rejected, not as a fact.
- Changing the embedding model or its size means re-embedding (and, for the size, a migration).
- Every item keeps its actor, decision id and investigation, so a lesson can always be traced to the person who taught it.
- Assumptions that rest on the maintainers' judgement, not on a source: the entity patterns (IPv4, dotted names,
  uppercase host names with a hyphen, "user <name>", decided action targets); the 90-day lesson review date; conflicts on
  entities only (Vigil's alerts carry no rule id).
