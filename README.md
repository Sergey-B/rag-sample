# RagSample

Учебный RAG (Retrieval-Augmented Generation) семпл на .NET 10: индексация документов
через OpenAI embeddings + pgvector, гибридный поиск (вектор + полнотекст, Reciprocal
Rank Fusion), LLM-реранк и генерация ответа со ссылками на источники.

Потоки запросов и индексации: [USE-CASES.md](USE-CASES.md).

## Что демонстрирует

- **Гибридный поиск** — векторная (pgvector, HNSW) и полнотекстовая (GIN) ветки, слитые
  через Reciprocal Rank Fusion (k=60), без калибровки ненормированных score.
- **Атомарная переиндексация** — DELETE + INSERT всех чанков документа одной batched-
  командой (один round-trip независимо от числа чанков) в одной транзакции;
  stale-чанки предыдущей версии не остаются.
- **LLM-реранк со structured output** — переупорядочивание кандидатов через gpt-4o и фолбэк
  на исходный порядок при непарсируемом ответе.
- **Самоподдерживающаяся схема** — таблица, индексы и idempotent-миграции создаются при старте.
- **Слоистая структура** — `Api` / `Core` / `Domain` / `Retrieval` / `Storage` с юнит-
  и интеграционными тестами.

## Требования

- [.NET SDK 10](https://dotnet.microsoft.com/download) — проект на `net10.0`.
- Docker — только для интеграционных тестов; без него они скипаются.
- Ключ OpenAI API и Postgres с расширением `pgvector` (поднимается шагом 1 ниже).

## Как запустить

1. Postgres с pgvector (схему приложение создаёт само при старте):

   ```bash
   docker run -d --name rag-postgres -e POSTGRES_PASSWORD=postgres -p 5432:5432 pgvector/pgvector:pg17
   ```

2. Ключ OpenAI — в user-secrets (не в appsettings.json):

   ```bash
   dotnet user-secrets init --project src/RagSample
   dotnet user-secrets set "OpenAI:ApiKey" "sk-..." --project src/RagSample
   ```

3. Строка подключения — через переменную окружения или `appsettings.json`
   (см. [src/RagSample/appsettings.example.json](src/RagSample/appsettings.example.json)):

   ```bash
   export ConnectionStrings__Postgres="Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=postgres"
   ```

4. Запуск:

   ```bash
   dotnet run --project src/RagSample
   ```

5. Проверка:

   ```bash
   curl -X POST http://localhost:5000/api/documents \
     -H "Content-Type: application/json" \
     -d '{"fileName":"notes.txt","content":"Postgres replication lag means...","docId":"notes"}'

   curl -X POST http://localhost:5000/api/query \
     -H "Content-Type: application/json" \
     -d '{"question":"what is replication lag?"}'
   ```

## API

| Метод | Путь | Тело запроса | Ответ |
|---|---|---|---|
| `POST` | `/api/documents` | `{ "fileName": string, "content": string, "docId"?: string }` | `200` строка-подтверждение |
| `POST` | `/api/query` | `{ "question": string }` | `200` `{ answer, sources[] }` |

`docId` необязателен — если не задан, используется `fileName`. Повторная загрузка с тем же
`docId` полностью заменяет предыдущую версию документа. `sources[]` — `{ documentName, chunkIndex,
relevance }`, где `relevance` — косинусная схожесть чанка. Ошибки валидации (пустой `question`/`docId`)
возвращают `400` ProblemDetails.

## Конфигурация

| Ключ | Назначение | Дефолт |
|---|---|---|
| `OpenAI:ApiKey` | ключ OpenAI | — (обязателен, иначе приложение не стартует) |
| `OpenAI:ChatModel` | модель чата (реранк + ответ); отсутствующее или пустое значение означает дефолт | `gpt-4o` |
| `OpenAI:EmbeddingModel` | модель эмбеддингов; отсутствующее или пустое значение означает дефолт | `text-embedding-3-small` |
| `OpenAI:Proxy` | прокси для трафика OpenAI (`http://`, `https://`, `socks5://`) — когда прямой доступ недоступен (например, регион-блок); чанковые тексты и вопросы идут через него | — (прямое соединение) |
| `ConnectionStrings:Postgres` | строка подключения к Postgres | — (обязательна) |
| `OpenAI:EmbeddingDimensions` | размерность эмбеддингов (создаёт колонку `vector(N)`; сверяется с `OpenAI:EmbeddingModel` на старте) | `1536` |
| `Rag:MinSimilarity` | минимальная косинусная схожесть для попадания в контекст; действует только на vector-матчи — keyword-only гибрид-матчи (без косинуса) проходят порог всегда (логируется) | `0.0` (без отсечения) |
| `Rag:CandidatePoolSize` | размер пула кандидатов для реранкера | `20` |
| `Rag:MaxContextChunks` | максимум чанков в контексте ответа | `5` |
| `Rag:FullTextLanguage` | словарь полнотекстового поиска PostgreSQL | `english` |
| `Logging:LogLevel:Microsoft.Extensions.AI` | уровень логов промптов/ответов LLM (`Debug` — полные промпты) | `Warning` |

Смена `EmbeddingDimensions` при существующей таблице уронит старт с сообщением
о необходимости переиндексации.

Ошибки валидации (пустой вопрос/DocId) возвращают 400 ProblemDetails;
прочие сбои — 500 без деталей наружу. Промпты и ответы LLM логируются (UseLogging),
ключевые точки флоу — логи `IndexingEngine` (Information), `RetrievalEngine` и
`PgVectorStore` (Debug).

⚠️ Приватность: промпты содержат текст проиндексированных документов. Уровень
категории `Microsoft.Extensions.AI` (см. `appsettings.example.json`) управляет этим:
`Warning` — промпты молчат, `Debug` — полный промпт в логах (для отладки).

## Архитектура

Поток запросов и индексации (детали — в [USE-CASES.md](USE-CASES.md)):

```mermaid
flowchart LR
    subgraph idx [Индексация]
        A["POST /api/documents"] --> C1[chunk] --> C2["embed (batch)"] --> C3["atomic upsert"]
    end
    subgraph qry [Запрос]
        B["POST /api/query"] --> R1[embed] --> R2["hybrid RRF k=60"] --> R3["LLM rerank + fallback"] --> R4["threshold + top-N"] --> R5["answer + sources"]
    end
    C3 --> DB[("pgvector")]
    R2 --> DB
```

```
src/RagSample
├── Program.cs                  — композиция: конфиг, middleware, старт схемы
├── RagServiceCollectionExtensions.cs — DI-сборка приложения (AddRagServices)
├── Core/                       [namespace RagSample.Core]
│   ├── RagPipeline.cs          — use-case фасад над тремя фазами
│   ├── IndexingEngine.cs       — фаза индексации: chunk → embed → atomic upsert
│   ├── AnswerComposer.cs       — фаза ответа: grounded prompt → chat → sources
│   └── DocumentChunker.cs      — разбиение текста на чанки с overlap
├── Domain/                     [namespace RagSample.Domain]
│   ├── Document.cs             — Document + DocumentChunk
│   ├── VectorEntry.cs, VectorSearchResult.cs — контракты store-данных
│   └── RagResponse.cs          — ответ use-case'а (+ SourceReference)
├── Api/                        [namespace RagSample.Api]
│   ├── RagEndpoints.cs         — HTTP-эндпоинты (/api/documents, /api/query)
│   └── RagExceptionHandler.cs  — ошибки валидации → 400 ProblemDetails
├── Retrieval/                  [namespace RagSample.Retrieval]
│   ├── RetrievalEngine.cs      — фаза поиска: embed → hybrid → rerank → top
│   ├── RetrievalSettings.cs    — retrieval-ручки (порог, пул, top-N)
│   └── ReRanker.cs             — LLM-реранк со structured output и фолбэком
└── Storage/                    [namespace RagSample.Storage]
    ├── IVectorStore.cs         — контракт store
    ├── PgVectorStore.cs        — доступ к данным: batched атомарная замена чанков
    ├── DocumentEmbeddingsSchema.cs — DDL и миграции схемы
    └── EmbeddingSettings.cs    — размерность эмбеддингов, сверка с моделью
```

Правило размещения: класс → папка своего namespace; записи, на которые
зависят все контексты, — в `Domain/`; слой политики фаз — в `Core/`.
Единственное исключение — `Program.cs` (top-level statements не неймспейсируются).

## Тесты

```bash
dotnet test
```

Юнит-тесты идут всегда; integration-тесты (`PgVectorStoreIntegrationTests`)
поднимают Postgres+pgvector через Testcontainers и требуют запущенного Docker —
без него они скипаются с сообщением, а не краснеют.

## Известные ограничения

Учебный семпл, а не production-решение. Осознанные упрощения:

- Язык полнотекстового поиска настраивается через `Rag:FullTextLanguage`
  (дефолт `english`; для русского корпуса — `russian`, включит стемминг словоформ).
  Смена языка пересоздаёт текстовый индекс при старте — без переэмбеддинга.
- `HybridSearchAsync` не принимает метадата-фильтры (нет поиска «только по этому документу»).
- Контекст собирается без бюджета токенов и без дедупликации перекрывающихся чанков.
- Реранк — pointwise-оценка через LLM (дорого и медленно) вместо cross-encoder.
- Эндпоинты открыты: без аутентификации и rate limiting.
