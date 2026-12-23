# Predictive Search API

> **XYZ Industrial Predictive Analytics** (JWT sign-in, admin-only CSV upload, dashboards, alarms) lives in [`xyz-predictive-analytics/`](xyz-predictive-analytics/README.md).

.NET API for the intelligence catalog. It calls the PostgreSQL functions in [postgres-db-code](https://github.com/ManjuriChd/postgres-db-code). The Angular app lives in a separate repository and should call these endpoints.

The catalog has 5,000,000 rows, so each response is one page. An empty `q` walks the full catalog. Pass `q` to search.

## Database

Apply the schema, functions, and seed from the database repo first:

```powershell
.\database\apply.ps1 -Password 'YOUR_POSTGRES_PASSWORD'
```

That creates the `predictive_search` database and `intelligence.search_models` / `intelligence.suggest`.

## Connection string

The default in `appsettings.json` uses user `postgres` and an empty password. Override it with user secrets (this does not commit the password):

```powershell
dotnet user-secrets set "ConnectionStrings:PredictiveSearch" "Host=localhost;Port=5432;Database=predictive_search;Username=postgres;Password=YOUR_POSTGRES_PASSWORD" --project PredictiveSearch.Api
```

Or set `ConnectionStrings__PredictiveSearch` in the environment.

## Run

```powershell
dotnet run --project PredictiveSearch.Api --launch-profile http
```

The API listens on `http://localhost:5080`. OpenAPI is at `http://localhost:5080/openapi/v1.json` in Development. Sample calls are in `PredictiveSearch.Api/PredictiveSearch.Api.http`.

CORS allows `http://localhost:4200`. Add other frontend origins under `Cors:Origins`.

## Endpoints

### `GET /api/models`

Pages and searches `intelligence.models`.

| Query | Default | Notes |
| --- | --- | --- |
| `q` | empty | Empty returns the full catalog. Exact model or provider (case-insensitive) returns only that name. Anything else matches by substring, then trigram similarity. |
| `sortKey` | `globalUsage` | `modelName`, `provider`, `launchDate`, `useCase`, `globalUsage`, `reliabilityScore` |
| `sortDir` | `desc` | `asc` or `desc` |
| `offset` | `0` | Zero or greater |
| `limit` | `20` | 1 to 100 |

```json
{
  "rows": [
    {
      "id": 1,
      "modelName": "Gemini 3",
      "provider": "Google",
      "launchDate": "2024-03-01",
      "useCase": "Search",
      "globalUsage": 88,
      "reliabilityScore": 91
    }
  ],
  "total": 5000000,
  "offset": 0,
  "limit": 20
}
```

Ask for the next page with `offset=20`, then `40`, until `offset >= total`.

### `GET /api/models/suggestions?q=gemni`

Type-ahead from `intelligence.suggest`. A score of `0` is the best match. Exact names rank first, then prefixes, then fuzzy matches. An empty `q` returns `[]`.

```json
[
  { "kind": "model", "value": "Gemini 3", "score": 0.12 },
  { "kind": "provider", "value": "Google", "score": 0.4 }
]
```
