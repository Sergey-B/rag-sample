# RagSample

Учебный RAG (Retrieval-Augmented Generation) семпл на .NET 10: индексация документов
через OpenAI embeddings + pgvector, гибридный поиск (вектор + полнотекст, Reciprocal
Rank Fusion), LLM-реранк и генерация ответа со ссылками на источники. Тот же
пайплайн экспонирован LLM-хостам по Model Context Protocol.

Потоки запросов и индексации: [USE-CASES.md](USE-CASES.md).

## Содержание

- [Что демонстрирует](#что-демонстрирует)
- [Требования](#требования)
- [Как запустить](#как-запустить)
- [Демонстрация на реальном документе](#демонстрация-на-реальном-документе)
- [API](#api)
- [MCP](#mcp)
- [База данных](#база-данных)
- [Конфигурация](#конфигурация)
- [Наблюдаемость](#наблюдаемость)
- [Troubleshooting](#troubleshooting)
- [Архитектура](#архитектура)
- [Тесты](#тесты)
- [Известные ограничения](#известные-ограничения)
- [Лицензия](#лицензия)

## Что демонстрирует

- **Гибридный поиск** — векторная (pgvector, HNSW) и полнотекстовая (GIN) ветки, слитые
  через Reciprocal Rank Fusion (k=60), без калибровки ненормированных score.
- **Атомарная переиндексация** — DELETE + INSERT всех чанков документа одной пакетной
  командой (batch), один round-trip независимо от числа чанков, в одной транзакции;
  stale-чанки предыдущей версии не остаются.
- **LLM-реранк со structured output** — переупорядочивание кандидатов через gpt-4o и фолбэк
  на исходный порядок при непарсируемом ответе.
- **MCP-интерфейс** — те же use-cases как инструменты для LLM-хостов (Streamable HTTP,
  `/mcp`): `rag_query` и `rag_index_document` над тем же пайплайном.
- **Схема создаётся автоматически** — таблица, индексы и idempotent-миграции — при старте приложения.
- **Слоистая структура** — `Api` / `Core` / `Domain` / `Retrieval` / `Storage` с юнит-
  и интеграционными тестами.

## Требования

- [.NET SDK 10](https://dotnet.microsoft.com/download) — проект на `net10.0`.
- Docker — только для интеграционных тестов; без него они скипаются.
- Ключ OpenAI API и Postgres с расширением `pgvector`
  ([pgvector/pgvector](https://github.com/pgvector/pgvector), поднимается шагом 1 ниже).

Ориентир по дефолтам (пул 20 кандидатов, до 5 чанков в контексте): один запрос —
порядка $0.003–0.005 и 3–8 секунд, основное время и стоимость — LLM-реранк;
индексация — копейки за эмбеддинги.

## Как запустить

1. Postgres с pgvector — `docker compose up -d` (файл [`compose.yaml`](compose.yaml);
   named volume сохраняет данные между перезапусками, `docker compose down -v` их удалит).
   Схему приложение создаёт само при старте.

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

Пример на большом реальном документе с вопросами и ответами — в разделе
[«Демонстрация на реальном документе»](#демонстрация-на-реальном-документе).
Ручные запросы без curl — в `src/RagSample/RagSample.http` (открывается в Rider
и VS Code с REST Client).

## Демонстрация на реальном документе

В `tests/RagSample.Tests/TestData/functional-domain-modeling-ru.txt` лежит русскоязычный
конспект подхода книги Скотта Влашина «Доменное моделирование в функциональном стиле»
(пересказ своими словами — книга защищена копирайтом, поэтому в фикстуре нет её
фрагментов). Тот же текст используется integration-тестом `RealContentIndexingTests`.

Загрузка:

```bash
python3 - <<'EOF' > /tmp/primer.json
import json
print(json.dumps({
    "docId": "functional-ddm",
    "fileName": "functional-domain-modeling-ru.txt",
    "content": open("tests/RagSample.Tests/TestData/functional-domain-modeling-ru.txt").read(),
}))
EOF
curl -X POST http://localhost:5000/api/documents \
  -H "Content-Type: application/json" --data-binary @/tmp/primer.json

curl -X POST http://localhost:5000/api/query \
  -H "Content-Type: application/json" \
  -d '{"question":"Почему валидацию размещают на границе системы, и что значит сделать недопустимые состояния непредставимыми?"}'
```

Пример ответа (текст зависит от модели; форма — контракт):

```json
{
  "answer": "Ограниченные значения переносят валидацию на границу системы: функция-конструктор ограниченного типа принимает сырые данные и возвращает либо значение, либо ошибку, поэтому невалидный EmailAddress создать невозможно. «Сделать недопустимые состояния непредставимыми» — проектировать типы так, чтобы невозможные комбинации не выражались: вместо флагов IsPaid/IsShipped используется выбор «корзина: пустая | активная | оплаченная», и невозможная комбинация не компилируется.",
  "sources": [
    { "documentName": "functional-domain-modeling-ru.txt", "chunkIndex": 1, "relevance": 0.42 },
    { "documentName": "functional-domain-modeling-ru.txt", "chunkIndex": 0, "relevance": 0.35 }
  ]
}
```

Ещё примеры «вопрос — ответ» по этому документу (текст зависит от модели;
форма и состав sources — контракт):

**В:** Чем выбор (sum type) лучше флагов при моделировании бизнес-правил?

**О:** Флаги допускают состояния, которых в бизнесе не существует: объект с полями
«оплачен», «отгружен» и отрицательной суммой компилируется, и каждый новый флаг
умножает число комбинаций, которые приходится гасить проверками в рантайме. Выбор
перечисляет допустимые альтернативы явно — «способ оплаты: карта | чек | наличные»,
и каждая альтернатива несёт только собственные данные. Case-матчинг по выбору обязан
быть исчерпывающим: когда бизнес добавляет новый вариант, компилятор перечисляет все
места, которые о нём ещё не знают. Правило «или» становится структурой типа, и
недопустимое состояние не компилируется.

*Sources: chunk 1 (relevance ≈ 0.40), chunk 2 (relevance ≈ 0.31)*

**В:** Как моделируется бизнес-процесс и обработка ошибок в пайплайне?

**О:** Процесс записывается композицией маленьких функций, каждая из которых принимает
вход одного типа и возвращает выход другого; типичный пайплайн заказа — валидация,
расчёт, подтверждение, сохранение — читается сверху вниз как бизнес-инструкция.
Ошибки не бросаются исключениями на каждом шаге: функция, которая может не справиться,
возвращает Result — «успех | ошибка», — и пайплайн комбинирует эти значения явно,
поэтому обработка сбоев видна в сигнатурах. Валидация выполняется один раз, первым
шагом на границе системы.

*Sources: chunk 2 (relevance ≈ 0.38), chunk 1 (relevance ≈ 0.29)*

Для русскоязычного корпуса задайте `Rag:FullTextLanguage=russian` — полнотекстовая
ветка будет приводить кириллические словоформы к основам (stemming), как в
`RealContentIndexingTests`.

## API

| Метод | Путь | Тело запроса | Ответ |
|---|---|---|---|
| `POST` | `/api/documents` | `{ "fileName": string, "content": string, "docId"?: string }` | `200` строка-подтверждение |
| `POST` | `/api/query` | `{ "question": string }` | `200` `{ answer, sources[] }` |
| `POST` | `/mcp` | MCP JSON-RPC (Streamable HTTP) | tools: `rag_query`, `rag_index_document` |

`docId` необязателен — если не задан, используется `fileName`. Повторная загрузка с тем же
`docId` полностью заменяет предыдущую версию документа. `sources[]` — `{ documentName, chunkIndex,
relevance }`, где `relevance` — косинусная схожесть чанка.

Ошибки: валидация (пустой `question`/`docId`) — `400` ProblemDetails; прочие сбои —
`500` без деталей наружу. Через MCP те же ошибки приходят как результат инструмента
с `isError: true` — сессия не рвётся.

## MCP

Тот же пайплайн доступен LLM-хостам через Model Context Protocol: endpoint `/mcp`
(Streamable HTTP, сессии через `Mcp-Session-Id`). Два инструмента:

- `rag_query` — вопрос → ответ + источники (та же форма, что у `POST /api/query`);
- `rag_index_document` — добавить документ или атомарно заменить предыдущую версию
  (та же семантика, что у `POST /api/documents`).

Подключение из MCP-клиента (пример для `opencode.json`):

```json
{
  "mcp": {
    "rag-sample": {
      "type": "remote",
      "url": "http://localhost:5000/mcp",
      "enabled": true
    }
  }
}
```

Endpoint открыт так же, как HTTP API (без аутентификации); модель, вызвавшая
`rag_query`, видит тот же результат use-case'а, включая заглушку на пустой базе.
Спецификация протокола: [modelcontextprotocol.io](https://modelcontextprotocol.io).

## База данных

Одна таблица `document_embeddings`, создаётся и мигрируется при старте
(`DocumentEmbeddingsSchema`):

| Колонка | Тип | Назначение |
|---|---|---|
| `id` | text, PK | `{docId}-chunk-{index}` |
| `doc_id` | text, NOT NULL | владелец чанка; атомарная замена выполняется по нему |
| `text` | text, NOT NULL | текст чанка |
| `embedding` | vector(N) | эмбеддинг; N = `OpenAI:EmbeddingDimensions` |
| `metadata` | jsonb, NOT NULL, DEFAULT '{}' | `{fileName, chunkIndex}` |
| `created_at` | timestamptz | момент вставки |
| `text_tsv` | tsvector, generated (STORED) | полнотекстовый столбец по `text`, словарь из `Rag:FullTextLanguage` |

Индексы: HNSW по `embedding` (`vector_cosine_ops`) — векторная ветка;
GIN по `text_tsv` — полнотекстовая ветка; btree по `doc_id` — атомарная замена.

## Конфигурация

| Ключ | Назначение | Дефолт |
|---|---|---|
| `OpenAI:ApiKey` | ключ OpenAI | — (обязателен, иначе приложение не стартует) |
| `OpenAI:ChatModel` | модель чата (реранк + ответ); пустое значение означает дефолт | `gpt-4o` |
| `OpenAI:EmbeddingModel` | модель эмбеддингов; пустое значение означает дефолт | `text-embedding-3-small` |
| `OpenAI:Proxy` | прокси для трафика OpenAI: `http`/`https`/`socks5`² | — (прямое соединение) |
| `ConnectionStrings:Postgres` | строка подключения к Postgres | — (обязательна) |
| `OpenAI:EmbeddingDimensions` | размерность эмбеддингов (создаёт колонку `vector(N)`; сверяется с моделью на старте) | `1536` |
| `Rag:MinSimilarity` | минимальная косинусная схожесть для попадания в контекст¹ | `0.0` (без отсечения) |
| `Rag:CandidatePoolSize` | размер пула кандидатов для реранкера | `20` |
| `Rag:MaxContextChunks` | максимум чанков в контексте ответа | `5` |
| `Rag:FullTextLanguage` | словарь полнотекстового поиска PostgreSQL | `english` |
| `Logging:LogLevel:Microsoft.Extensions.AI` | уровень логов промптов/ответов LLM (см. [Наблюдаемость](#наблюдаемость)) | `Warning` |

¹ Порог действует только на vector-матчи: совпадения только по полнотекстовой ветке
не имеют косинуса и проходят порог всегда (событие логируется).
² Через прокси идут чанковые тексты и вопросы; прямой доступ может быть закрыт
регион-блоком OpenAI (403) — тогда прокси обязателен.

Смена `EmbeddingDimensions` при существующей таблице уронит старт с сообщением
о необходимости переиндексации.

## Наблюдаемость

Промпты и ответы LLM логируются (`UseLogging`), ключевые точки флоу — логи
`IndexingEngine` (Information), `RetrievalEngine` и `PgVectorStore` (Debug).

⚠️ Приватность: промпты содержат текст проиндексированных документов. Уровень
категории `Microsoft.Extensions.AI` (см. `appsettings.example.json`) управляет этим:
`Warning` — промпты молчат, `Debug` — полный промпт в логах (для отладки).
Через настроенный `OpenAI:Proxy` те же тексты идут наружу — выбирайте прокси,
которым доверяете.

## Troubleshooting

| Симптом | Причина и решение |
|---|---|
| Старт: `OpenAI:ApiKey is not configured` | ключ не задан — `dotnet user-secrets set` или env `OpenAI__ApiKey` |
| Старт: `Connection string 'Postgres' is not configured` | задать env `ConnectionStrings__Postgres` или `appsettings.json` |
| Старт: `... requires re-indexing ...` | существующая таблица другой размерности — указать корректные `OpenAI:EmbeddingDimensions` или очистить таблицу |
| Старт: `OpenAI:Proxy must be an absolute proxy URI ...` | значение прокси — не URI со схемой `http`/`https`/`socks5` |
| `403 unsupported_country_region_territory` на вызовах OpenAI | регион-блок прямого доступа — настроить `OpenAI:Proxy` (SOCKS5 env-переменными не передаётся, только через конфиг) |
| `429 insufficient_quota: credit_balance_exhausted` | на аккаунте OpenAI нет кредитов — пополнить биллинг |
| Тесты «skipped» | нет запущенного Docker — интеграционные тесты скипаются штатно, это не ошибка |

## Архитектура

Поток запросов и индексации (детали — в [USE-CASES.md](USE-CASES.md)):

```mermaid
flowchart LR
    subgraph idx [Индексация]
        A["POST /api/documents"] --> C1[chunk] --> C2["embed (batch)"] --> C3["atomic upsert"]
        N["MCP rag_index_document"] --> C1
    end
    subgraph qry [Запрос]
        B["POST /api/query"] --> R1[embed] --> R2["hybrid RRF k=60"] --> R3["LLM rerank + fallback"] --> R4["threshold + top-N"] --> R5["answer + sources"]
        M["MCP rag_query"] --> R1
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
│   ├── RagMcpTools.cs          — MCP-инструменты rag_query / rag_index_document (/mcp)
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

Ключ OpenAI для тестов **не нужен** — все вызовы модели подменены тестовыми даблами.
Покрытие:

- **юнит** — движки и пайплайн на даблах, без сети;
- **интеграционные (`PgVectorStoreIntegrationTests`)** — Postgres+pgvector через
  Testcontainers, требуют Docker (без него скипаются с сообщением, а не краснеют);
- **MCP-endpoint (`RagMcpEndpointIntegrationTests`)** — raw JSON-RPC против приложения
  в памяти: handshake, tools/list, tools/call, ошибки инструментов;
- **real-content (`RealContentIndexingTests`)** — реальный русскоязычный документ
  из `TestData` через полный пайплайн индексации и русский словарь полнотекста.

## Известные ограничения

Учебный семпл, а не production-решение. Осознанные упрощения:

- Язык полнотекстового поиска настраивается через `Rag:FullTextLanguage`
  (дефолт `english`; для русского корпуса — `russian`, включит приведение словоформ
  к основам (stemming)). Смена языка пересоздаёт текстовый индекс при старте —
  без переэмбеддинга.
- `HybridSearchAsync` не принимает метадата-фильтры (нет поиска «только по этому документу»).
- Контекст собирается без бюджета токенов и без дедупликации перекрывающихся чанков.
- Реранк — pointwise-оценка через LLM (дорого и медленно) вместо cross-encoder.
- Эндпоинты открыты: без аутентификации и rate limiting.

## Лицензия

Код и документация поставляются «как есть», без явной лицензии — учебный пример,
используйте идеи и код на своё усмотрение. Текст фикстуры — пересказ своими словами
идей книги Влашина, без заимствованных фрагментов.
