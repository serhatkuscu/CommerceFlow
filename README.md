# CommerceFlow

[![CI](https://github.com/serhatkuscu/CommerceFlow/actions/workflows/ci.yml/badge.svg)](https://github.com/serhatkuscu/CommerceFlow/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

**How do you modernize an old order system without breaking it?**

CommerceFlow is a hands-on answer in .NET. It starts with a deliberately old-fashioned
order-management system, where the business rules live in a stored procedure, and moves it to a
modular, tested architecture one small step at a time. The old system stays in the repository and
keeps working, so you can compare before and after.

It is a learning project: the legacy flaws are planted on purpose, and the ERP is a fake.

## What it demonstrates

- **Pin down the old behavior first.** Characterization tests record what the legacy system really
  does, including its known quirks, before anything is replaced.
- **Replace it gradually (strangler fig).** A new API runs alongside the legacy one against the same
  database and stored procedures. Legacy application code is not rewritten.
- **Prove new logic before trusting it.** The C# stock-reservation logic is compared with the real
  stored procedure in tests. It is not connected to order creation yet.
- **Never lose the "order created" message.** The order and its outbox message are saved in one
  transaction. A test makes the message insert fail and checks that the order and stock change are
  rolled back too. A separate worker then delivers the messages.
- **Survive a crash without doing the work twice.** A test kills the real worker halfway through a
  message, restarts it, and checks that the message is delivered again but the order is listed once.
- **Enforce the architecture with tests.** A forbidden dependency between layers fails the build's
  test run.

## Architecture

```mermaid
flowchart LR
    Client([Client])

    subgraph New["New: src/"]
        Api["CommerceFlow.Api"]
        Ordering["Ordering module"]
        Inventory["Inventory module<br/>(verified in tests, not wired in)"]
        Worker["CommerceFlow.Worker<br/>(Hangfire, every minute)"]
        Api --> Ordering
        Worker --> Ordering
    end

    subgraph Old["Legacy: legacy/"]
        Web["Legacy.Web"]
        Layers["BLL and DAL"]
        Job["ErpExportJob"]
        Web --> Layers
    end

    subgraph Db["SQL Server"]
        Proc["usp_CreateOrder"]
        Tables[("Orders, Products")]
        Outbox[("OutboxMessages")]
        Requests[("ErpExportRequests")]
        Proc --> Tables
    end

    Client --> Api
    Client --> Web
    Ordering -->|same transaction| Proc
    Ordering -->|same transaction| Outbox
    Ordering -.->|dispatches pending messages| Outbox
    Ordering -->|lists the order once| Requests
    Layers --> Proc
    Job --> Tables
    Job --> Erp["FakeErp"]
    Inventory -.->|reads stock| Tables
```

Each module is split into `Domain`, `Application` and `Infrastructure`. `Domain` depends on nothing;
`Infrastructure` holds the SQL code.

## Status

| Milestone | What it covers | Status |
|---|---|---|
| M0 | Legacy system and the tests that describe it | Done |
| M1 | New API skeleton: logging, correlation IDs, error handling, architecture tests | Done |
| M2 | Ordering: read and create orders through the new API | Done |
| M3 | Inventory: stock rules in C#, checked against the stored procedure | Done, not wired into order creation |
| M4 | Outbox: reliable "order created" messages | Done. Orders are listed for the ERP; sending them is M5 |
| M5–M9 | ERP resilience, warehouse routing, search, observability, extracting a service | Planned |

The [roadmap](docs/roadmap.md) records what each milestone delivered and what was left out, and why.

## Run it

You need the [.NET SDK](https://dotnet.microsoft.com/download) (8.0 or later, with the .NET 8 runtime)
and Docker. Commands are PowerShell, run from the repository root.

**1. Start SQL Server.** Pick a strong password: at least 8 characters, mixing upper case, lower case,
digits and symbols. It is used only for this local container.

```powershell
$password = "<YOUR_LOCAL_SA_PASSWORD>"
docker run -e "ACCEPT_EULA=Y" -e "MSSQL_SA_PASSWORD=$password" -p 14330:1433 --name commerceflow-sql -d mcr.microsoft.com/mssql/server:2022-latest
```

Port 14330 avoids a clash with a SQL Server already installed on your machine. Give the container
about 30 seconds to start.

**2. Create the database and sample data.**

```powershell
$env:COMMERCEFLOW_DB_CONNECTION = "Server=localhost,14330;Database=CommerceFlowDb;User Id=sa;Password=$password;TrustServerCertificate=True;"
$env:CommerceFlowEnvironment = "Development"
dotnet run --project database/CommerceFlow.Database.Migrations -- migrate
dotnet run --project database/CommerceFlow.Database.Migrations -- reset-data
```

`migrate` is safe to repeat. `reset-data` **deletes all data** and loads the samples again; it refuses
to run unless `CommerceFlowEnvironment` is `Development` or `Test`.

**3. Start the new API** in the same terminal.

```powershell
dotnet run --project src/CommerceFlow.Api --launch-profile http
```

Open <http://localhost:5160/swagger> and send this to `POST /api/orders`:

```json
{ "customerId": 1, "items": [{ "productId": 1, "quantity": 2 }] }
```

You get `201 Created` with the new order's ID, and a row appears in `dbo.OutboxMessages`. Then ask for
5 units of product 5, which has only 1 in stock: you get `400` with the reason, and nothing is saved.

**4. Start the worker** in a second terminal, with `COMMERCEFLOW_DB_CONNECTION` set as in step 2.

```powershell
dotnet run --project src/CommerceFlow.Worker
```

Within about a minute the message gets a `ProcessedAtUtc` and the order appears in
`dbo.ErpExportRequests`, the list of orders to send to the ERP. Nothing is sent yet.

**Clean up** with `docker rm -f commerceflow-sql`. This also deletes the database.

<details>
<summary><b>Run the legacy system too</b></summary>

Each command needs its own terminal. Set `COMMERCEFLOW_DB_CONNECTION` as in step 2 for the web API and
the export job.

```powershell
# Fake ERP
$env:ASPNETCORE_URLS = "http://localhost:5296"
dotnet run --project legacy/CommerceFlow.FakeErp --no-launch-profile
```

```powershell
# Legacy web API: http://localhost:5131/swagger
$env:ASPNETCORE_URLS = "http://localhost:5131"
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project legacy/CommerceFlow.Legacy.Web --no-launch-profile
```

```powershell
# Exports pending orders to the fake ERP once, then exits
$env:COMMERCEFLOW_ERP_URL = "http://localhost:5296"
dotnet run --project legacy/CommerceFlow.Legacy.ErpExportJob
```

</details>

## Run the tests

```powershell
dotnet test CommerceFlow.sln
```

Docker must be running: the integration tests start their own temporary SQL Server containers and do
not touch your local database. Without Docker, these still run:

```powershell
dotnet test tests/CommerceFlow.ArchitectureTests
dotnet test tests/CommerceFlow.Modules.Ordering.Domain.Tests
dotnet test tests/CommerceFlow.Modules.Inventory.Domain.Tests
dotnet test tests/CommerceFlow.Api.Tests --filter "FullyQualifiedName!~IntegrationTests"
```

## Find your way around

| Folder | Contents |
|---|---|
| [`legacy/`](legacy) | The old system: web API, business and data layers, ERP export job, fake ERP |
| [`src/`](src) | The new system: API, background worker, Ordering module, Inventory module |
| [`database/`](database) | Schema, stored procedures and sample data, shared by both |
| [`tests/`](tests) | Tests for both systems |
| [`docs/`](docs) | Decisions and background |

Good places to start reading:

- [`OrderWriter.cs`](src/Modules/Ordering/CommerceFlow.Modules.Ordering.Infrastructure/OrderWriter.cs): order and outbox message in one transaction
- [`OutboxDispatcher.cs`](src/Modules/Ordering/CommerceFlow.Modules.Ordering.Infrastructure/OutboxDispatcher.cs): delivering those messages, one lock and one transaction each
- [`WorkerCrashTests.cs`](tests/CommerceFlow.Worker.Tests/WorkerCrashTests.cs): killing the worker at the worst moment
- [`OrderWriteIntegrationTests.cs`](tests/CommerceFlow.Api.Tests/OrderWriteIntegrationTests.cs): what happens when the outbox insert fails
- [`ReservationPlannerShadowTests.cs`](tests/CommerceFlow.Modules.Inventory.Infrastructure.Tests/ReservationPlannerShadowTests.cs): new logic checked against the old
- [Legacy technical debt](docs/legacy-technical-debt.md): what is wrong with the old system, on purpose
- [Acceptance criteria](docs/acceptance-criteria.md): the legacy behavior and how each part is verified

## License

[MIT](LICENSE). Use it, change it, learn from it.
