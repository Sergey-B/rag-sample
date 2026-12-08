# Use cases (sequence diagrams)

Актуальные сценарии решения.

> Синхронизировано с кодом слоистой структуры
> `Api` / `Core` / `Domain` / `Retrieval` / `Storage` (2026-12-07).

Участники:

| Участник | Что это | Файл |
|---|---|---|
| Client | HTTP-клиент | — |
| API | Minimal API эндпоинты | [RagEndpoints.cs](src/RagSample/Api/RagEndpoints.cs) |
| Pipeline | `RagPipeline` — фасад трёх фаз | [RagPipeline.cs](src/RagSample/Core/RagPipeline.cs) |
| Indexing | `IndexingEngine` — фаза индексации | [IndexingEngine.cs](src/RagSample/Core/IndexingEngine.cs) |
| Retrieval | `RetrievalEngine` — фаза поиска | [RetrievalEngine.cs](src/RagSample/Retrieval/RetrievalEngine.cs) |
| Answers | `AnswerComposer` — фаза ответа | [AnswerComposer.cs](src/RagSample/Core/AnswerComposer.cs) |
| Chunker | `DocumentChunker` | [DocumentChunker.cs](src/RagSample/Core/DocumentChunker.cs) |
| Embedder | `IEmbeddingGenerator` (OpenAI `text-embedding-3-small`) | — |
| ReRanker | `ReRanker` (structured output поверх `IChatClient`) | [ReRanker.cs](src/RagSample/Retrieval/ReRanker.cs) |
| Chat | `IChatClient` (OpenAI `gpt-4o`) | — |
| Store | `PgVectorStore` (`IVectorStore`) | [PgVectorStore.cs](src/RagSample/Storage/PgVectorStore.cs) |
| Schema | `DocumentEmbeddingsSchema` — DDL и миграции | [DocumentEmbeddingsSchema.cs](src/RagSample/Storage/DocumentEmbeddingsSchema.cs) |
| PG | PostgreSQL + pgvector | — |

Валидация конфигурации (`OpenAI:ApiKey`, строка подключения, `Rag:*`) происходит на старте
(`Program.cs` + `RetrievalSettings`/`EmbeddingSettings`) — невалидное значение уронит приложение
с понятным сообщением, а не вернёт 500 на каждый запрос.

---

## UC-1: Инициализация схемы (startup)

Выполняется один раз до `app.Run()`. Приложение не начнёт принимать трафик, пока схема не готова.

```mermaid
sequenceDiagram
    autonumber
    participant App as Program.cs
    participant Schema as DocumentEmbeddingsSchema
    participant PG as PostgreSQL

    App->>App: Проверка конфигурации (ApiKey, connection string, Rag:*)
    App->>Schema: InitializeAsync(ct)
    Schema->>PG: CREATE EXTENSION IF NOT EXISTS vector
    Schema->>PG: SELECT format_type(...) FROM pg_attribute WHERE attrelid = to_regclass('document_embeddings')

    alt Таблица существует с другой размерностью embedding
        Schema-->>App: InvalidOperationException ("... requires re-indexing ...")
        Note over App: Приложение не стартует: смена размерности требует переиндексации
    else Таблицы нет или размерность совпадает
        Schema->>PG: CREATE TABLE IF NOT EXISTS (id, doc_id NOT NULL, text, vector(N), metadata JSONB NOT NULL DEFAULT '{}', created_at)
        Schema->>PG: DO $$ ... RENAME COLUMN source_id TO doc_id $$ — миграция старого имени
        Schema->>PG: UPDATE backfill doc_id = regexp_replace(id, '-chunk-N$', '')
        Schema->>PG: ALTER TABLE ADD COLUMN IF NOT EXISTS text_tsv (GENERATED ALWAYS AS to_tsvector STORED)
        Schema->>PG: CREATE INDEX gin(text_tsv)
        Schema->>PG: DROP INDEX idx_embeddings_source
        Schema->>PG: CREATE INDEX btree(doc_id)
        Schema->>PG: CREATE INDEX hnsw(embedding vector_cosine_ops)
        Schema->>PG: metadata: jsonb_set 'source' → 'fileName', backfill NULL → '{}'
        Schema->>PG: ALTER COLUMN doc_id/metadata SET NOT NULL, metadata SET DEFAULT '{}'
        Schema-->>App: успех (весь прогон idempotent — безопасен при повторном старте)
    end

    App->>App: AddRagServices (DI), UseExceptionHandler, MapRagEndpoints, app.Run()
```

---

## UC-2: Индексация документа (`POST /api/documents`)

Атомарная замена всех чанков одного `docId`: старая версия удаляется и вставляется новая
в одной транзакции — сбой посреди вставки не оставит документ частично проиндексированным
или частично удалённым.

```mermaid
sequenceDiagram
    autonumber
    participant C as Client
    participant API as POST /api/documents
    participant P as RagPipeline
    participant I as IndexingEngine
    participant Ch as DocumentChunker
    participant E as Embedder
    participant S as Store
    participant PG as PostgreSQL

    C->>API: POST {fileName, content, docId?}
    API->>API: docId = request.DocId ?? fileName
    API->>P: IndexDocumentAsync(document, ct)
    P->>I: IndexAsync(document, ct)

    I->>I: Guards: DocId не пустой, Content не null
    I->>Ch: ChunkText(content, docId)
    Ch-->>I: chunks[] ({Id = docId-chunk-i, Text, ChunkIndex})

    alt Пустой документ (0 чанков)
        Note over I: OpenAI SDK отвергает пустой список входов,<br/>но старую версию документа всё равно нужно очистить
        I->>S: UpsertDocumentAsync(docId, [], ct)
        S->>PG: BEGIN
        S->>PG: DELETE FROM document_embeddings WHERE doc_id = docId
        S->>PG: COMMIT
    else Есть чанки
        I->>E: GenerateAsync(тексты всех чанков, ct)
        Note over I,E: Один батч-запрос вместо N последовательных вызовов
        E-->>I: embeddings[] (позиционно соответствуют chunks)
        I->>I: Guard: embeddings.Count == chunks.Count<br/>(иначе исключение — без молчаливого усечения)
        I->>I: chunks.Zip(embeddings) → VectorEntry[] (metadata: fileName, chunkIndex)
        I->>S: UpsertDocumentAsync(docId, entries, ct)
        S->>PG: BEGIN
        S->>PG: DELETE FROM document_embeddings WHERE doc_id = docId
        Note over PG: Удаляет и чанки предыдущей версии с более высокими индексами (stale chunks)
        S->>PG: INSERT ... SELECT FROM unnest(id[], doc_id[], text[],<br/>embedding[], metadata[]) AS u(...)<br/>ON CONFLICT (id) DO UPDATE SET text, embedding, metadata
        Note over PG: Все чанки одной batched-командой:<br/>один round-trip на документ, не N
        S->>PG: COMMIT
    end

    API-->>C: 200 "Document indexed successfully"
```

Повторная загрузка документа с тем же `docId`, но меньшим числом чанков, не оставляет
устаревших чанков в БД — они удалены на шаге DELETE.

---

## UC-3: Запрос к базе знаний (`POST /api/query`)

Гибридный поиск (вектор + полнотекст), фильтр по чистой косинусной схожести,
реранк с фолбэком, ответ LLM со списком источников.

```mermaid
sequenceDiagram
    autonumber
    participant C as Client
    participant API as POST /api/query
    participant P as RagPipeline
    participant Ret as RetrievalEngine
    participant E as Embedder
    participant S as Store
    participant PG as PostgreSQL
    participant R as ReRanker
    participant A as AnswerComposer
    participant Chat as Chat (OpenAI)

    C->>API: POST {question}
    API->>P: QueryAsync(question, ct)
    P->>Ret: RetrieveAsync(question, ct)
    Ret->>Ret: Guard: question не пустой

    Ret->>E: GenerateVectorAsync(question, ct)
    E-->>Ret: query vector (float[1536])

    Ret->>S: HybridSearchAsync(vector, question, settings.CandidatePoolSize, ct)
    S->>PG: CTE vector_results: ORDER BY embedding <=> query LIMIT topK
    S->>PG: CTE text_results: ts_rank(text_tsv, plainto_tsquery) LIMIT topK
    Note over PG: text_tsv — материализованный столбец, читается через GIN-индекс
    S->>PG: FULL OUTER JOIN по id
    Note over PG: similarity = cosine (1 - (embedding <=> query))<br/>score = RRF: Σ 1/(k + rank), k=60 — по позициям,<br/>без калибровки ненормированных score
    S-->>Ret: candidates (Similarity = косинусная схожесть, Score = RRF-балл)

    Ret->>R: ReRankAsync(question, candidates, ct)
    Note over Ret,R: Реранк до порога: строгий minSimilarity<br/>не должен «голодать» реранкер

    alt Есть кандидаты
        R->>Chat: GetResponseAsync(prompt, ct) — structured output ReRankScores
        Chat-->>R: {"Scores": [...]}
        alt Парсинг успешен и длина совпадает
            R-->>Ret: кандидаты, отсортированные по оценкам LLM
        else JsonException / длина не совпадает / пустой список
            R-->>Ret: исходный порядок (fallback)
            Note over R: Парсинг происходит лениво в .Result — внутри try,<br/>непарсируемый ответ не роняет запрос
        end
    end

    Ret->>Ret: top = reranked.Where(!MatchedByVector || Similarity >= MinSimilarity)<br/>.Take(MaxContextChunks)
    Note over Ret: Порог — последний рубеж, в терминах схожести,<br/>keyword-совпадение (MatchedByVector = false) порог не отсекает
    Ret-->>P: top

    alt top не пуст
        P->>A: ComposeAsync(question, top, ct)
        A->>Chat: GetResponseAsync([system: "answer ONLY from context", user: question], ct)
        Chat-->>A: answer
        A->>A: sources = top → SourceReference.From (DocumentName, ChunkIndex, Relevance = Similarity)
        A-->>P: RagResponse {Answer, Sources}
    else top пуст
        P->>P: RagResponse {Answer = NoContextAnswer, Sources = []}
        Note over P: Без вызова LLM — grounded-промпт лишь попросил бы<br/>модель вернуть ту же заглушку
    end

    P-->>API: RagResponse
    API-->>C: 200 {answer, sources}
```

---

## UC-4: MCP-инструменты (`POST /mcp`)

Тот же пайплайн, экспонированный LLM-хостам по Model Context Protocol
(Streamable HTTP). Инструменты — тонкие адаптеры над `RagPipeline`:
контракты и валидация зеркалят UC-2/UC-3.

```mermaid
sequenceDiagram
    autonumber
    participant M as MCP Client (LLM host)
    participant EP as POST /mcp
    participant T as RagMcpTools
    participant P as RagPipeline
    participant DB as pgvector
    participant OAI as OpenAI

    M->>EP: initialize (protocolVersion, clientInfo)
    EP-->>M: serverInfo (rag-sample) + Mcp-Session-Id
    M->>EP: notifications/initialized
    M->>EP: tools/list
    EP-->>M: rag_query, rag_index_document (schemas + annotations)

    M->>EP: tools/call rag_query {question}
    EP->>T: QueryAsync(question, ct) — активация из скоупа запроса
    T->>P: QueryAsync(question, ct)
    P->>OAI: embed + chat (тот же пайплайн, что UC-3)
    P->>DB: hybrid search
    P-->>T: RagResponse
    EP-->>M: result.content (JSON answer + sources)

    M->>EP: tools/call rag_index_document {fileName, content, docId?}
    EP->>T: IndexAsync — docId ?? fileName
    T->>P: IndexDocumentAsync(document, ct) — атомарная замена (UC-2)
    EP-->>M: "Document indexed successfully"
```

Ошибка внутри инструмента (валидация, недоступный OpenAI, сбой хранилища) приходит
клиенту как `isError: true`-результат с сообщением — сессия сохраняется.

---

## Пути ошибок (сводка)

| Сценарий | Поведение |
|---|---|
| Пустой/blank `question` | `ArgumentException` из guard → 400 ProblemDetails (`RagExceptionHandler`) |
| Пустой/blank `DocId` | `ArgumentException` из guard → 400 ProblemDetails (`RagExceptionHandler`) |
| Пустой `content` | Документ корректно «очищается»: DELETE старых чанков без вызова эмбеддингов |
| Несовпадение числа эмбеддингов и чанков | `InvalidOperationException` из `IndexingEngine` — документ не индексируется частично |
| Непарсируемый ответ реранкера | Fallback на исходный порядок кандидатов, запрос не падает |
| Ошибка внутри MCP-инструмента | `isError: true`-результат с сообщением, сессия не рвётся (UC-4) |
| Ничего не найдено (`top` пуст) | Ответ-заглушка `NoContextAnswer` без вызова LLM, `sources: []` |
| Несовпадение числа оценок реранкера | Fallback на исходный порядок |
| Смена `OpenAI:EmbeddingDimensions` при существующей таблице | Падение при старте с сообщением о необходимости переиндексации |
| Отмена запроса (`ct`) | Пробрасывается во все I/O: эмбеддинги, SQL (DELETE/INSERT/SELECT), чат-вызовы |
| Сбой транзакции при индексации | ROLLBACK — документ остаётся в предыдущей целостной версии |
