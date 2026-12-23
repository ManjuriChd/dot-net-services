# XYZ Industrial Predictive Analytics API

.NET 10 API for the XYZ predictive analytics product described in *Industrial Predictive Analytics Architecture* (revision 1.2). It provides:

- **Sign-in with JWT.** Access tokens last 2 hours. A rotating refresh token lives in an HttpOnly cookie. Logout revokes the session immediately, and signing in again issues a new JWT.
- **Roles from the database:** `admin`, `manager` and `user`.
- **Admin-only CSV upload.** Files are parsed in the background and seeded into PostgreSQL. Managers and users get `403`.
- **Two dashboards.** The admin dashboard covers data volume, quality, import history and users. The operations dashboard, for every role, covers asset health and open alarms.
- **Alarm detection.** Limit breaches and 3σ/4σ anomalies are detected, and every user who can see the plant gets a message, stored in the inbox and pushed live over SignalR.
- **Assets, sensor trends, and the alarm workflow:** acknowledge, investigate, resolve, close.

The database lives in [postgres-db-code/xyz-predictive-analytics](https://github.com/ManjuriChd/postgres-db-code/tree/main/xyz-predictive-analytics), and the Angular UI in [frontend-angular-code/xyz-predictive-analytics](https://github.com/ManjuriChd/frontend-angular-code/tree/main/xyz-predictive-analytics).

## Run locally

1. Create the database:

   ```powershell
   cd ..\..\postgres-db-code\xyz-predictive-analytics
   .\apply.ps1 -Password 'YOUR_POSTGRES_PASSWORD'
   ```

2. Point the API at it. The development settings already contain a signing key; every other environment must set its own.

   ```powershell
   cd src\Xyz.PredictiveAnalytics.Api
   dotnet user-secrets set "ConnectionStrings:Xyz" "Host=localhost;Port=5432;Database=xyz_predictive_analytics;Username=postgres;Password=YOUR_POSTGRES_PASSWORD"
   ```

3. Run it. It listens on <http://localhost:5090>, and the OpenAPI document is at `/openapi/v1.json` in Development.

   ```powershell
   dotnet run --launch-profile http
   ```

Seeded accounts:

| Email | Password | Role |
|---|---|---|
| admin@xyz.local | Admin@123 | admin |
| manager@xyz.local | Manager@123 | manager |
| user@xyz.local | User@123 | user |

Change these passwords before the database is reachable by anyone else.

## Tests

```powershell
dotnet test
```

The tests run the real HTTP pipeline (JWT validation, role policies, cookies, rate limiting) with in-memory fakes for the database. They cover:

- The 2-hour token lifetime.
- Refresh rotation.
- Logout revocation, and a new JWT on re-login.
- Upload returns `403` for manager and user, `401` with no token, `202` for admin, and `400` for other file types.
- Admin-only dashboard access.
- The CSV parser.

`scripts/smoke-test.ps1` checks the whole flow against a running API and a freshly seeded database. It signs in as each role, uploads the sample files as admin, confirms alarm messages reach every role, and runs the alarm workflow, refresh, logout and re-login.

```powershell
.\scripts\smoke-test.ps1 -SampleDir ..\..\postgres-db-code\xyz-predictive-analytics\sample-data
```

## Configuration

| Key | Default | Notes |
|---|---|---|
| `ConnectionStrings:Xyz` | — | Required. Key/value or `postgres://` URL. |
| `Auth:SigningKey` | empty | Required, at least 32 bytes. Only Development has one. |
| `Auth:AccessTokenMinutes` | 120 | Access token (JWT) lifetime. |
| `Auth:RefreshTokenDays` | 14 | Refresh cookie lifetime; rotated on every refresh. |
| `Import:MaxFileBytes` | 26214400 | 25 MB upload limit. |
| `Import:OrganizationCode` | XYZ | Organization that imported plants belong to. |
| `Import:StoragePath` | temp folder | Where uploads wait for the import worker. |
| `Simulator:Enabled` | false (true in Development) | Appends a reading per sensor every `IntervalSeconds`, with occasional spikes so alarms can be demonstrated. |
| `Cors:Origins` | `[]` (`http://localhost:4300` in Development) | Needed only when the UI is served from another origin without a proxy. |

Environment variables use `__`, for example `ConnectionStrings__Xyz` and `Auth__SigningKey`. `PORT` overrides the listen port.

## Endpoints

| Method | Path | Who | Purpose |
|---|---|---|---|
| POST | `/api/auth/login` | anyone | Email and password. Returns `{ accessToken, expiresAt, expiresInSeconds, user }` and sets the `xyz_refresh` cookie. Limited to 10 attempts per minute per IP. |
| POST | `/api/auth/refresh` | refresh cookie | New 2-hour token. The old refresh token stops working. |
| POST | `/api/auth/logout` | refresh cookie or token | Revokes the session; its access tokens get `401` at once. |
| GET | `/api/auth/me` | signed in | Current user and role. |
| POST | `/api/data/upload` | **admin** | Multipart `file` field, `.csv` only. Returns `202` with the import job. |
| GET | `/api/data/uploads`, `/api/data/uploads/{id}` | **admin** | Import history, and one job with its row errors. |
| GET | `/api/dashboard/admin-summary` | **admin** | Admin dashboard. |
| GET | `/api/dashboard/ops-summary` | signed in | Operations dashboard for visible plants. |
| GET | `/api/assets`, `/api/assets/{id}` | signed in | Assets; one asset with its sensors and latest values. |
| GET | `/api/sensors/{id}/readings?from&to&limit` | signed in | Trend data. Defaults to the 7 days up to the latest reading. |
| GET | `/api/alerts?openOnly&severity&assetId` | signed in | Alarms on visible plants. |
| PATCH | `/api/alerts/{id}` | signed in | `{ "status": "acknowledged" \| "investigating" }` for anyone; `resolved` and `closed` for manager or admin. |
| GET | `/api/messages?unreadOnly` | signed in | Your inbox and unread count. |
| PATCH | `/api/messages/{id}/read`, `/api/messages/read-all` | signed in | Mark messages as read. |
| WS | `/hubs/alarms` | signed in | SignalR. Events: `message` (a new inbox message for you) and `readingsUpdated`. Browsers pass the token as `?access_token=`. |
| GET | `/health` | anyone | Liveness. |

## Upload format

Only `.csv` files are accepted. Columns can be in any order. The required columns are `plant_code`, `asset_code`, `sensor_tag`, `timestamp_utc` and `value`. `unit` is optional, and so is `quality_code` (`good`, `bad` or `uncertain`; default `good`).

- **CSV:** comma-separated, header row, double-quoted fields allowed.

Rows that fail validation are rejected individually; up to 100 errors are kept on the job. Plants, assets and sensors are created on first sight. A reading for an existing sensor and timestamp is updated, not duplicated. After each import, alarms are evaluated, and the uploading admin gets an import-result message.

## Layout

```
src/Xyz.PredictiveAnalytics.Api/
  Auth/         JWT, refresh-token sessions, login/refresh/logout endpoints, policies
  DataImport/   upload endpoint, parser, job repository (binary COPY + industrial.apply_import), background worker
  Messaging/    inbox, SignalR hub, alarm evaluation (industrial.evaluate_alarms)
  Alerts/       alarm list and status workflow
  Assets/       assets, sensors, trends
  Dashboard/    admin and operations summaries
  Simulation/   development sensor feed
  Audit/        audit log
tests/Xyz.PredictiveAnalytics.Tests/
scripts/smoke-test.ps1
```

Data access uses Npgsql directly with SQL functions in the database, like the other services in this repository. The architecture document mentions EF Core; that can be added later if you prefer it.
