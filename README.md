# MCM Case Manager

A case management system for Missing Children Minnesota (MCM): people, inquiries, intakes,
cases, activities, referrals, tips, documents and follow-up tasks, for a small all-volunteer
team. No AI features. Hosted on a Kubernetes cluster with PostgreSQL; people sign in with a
Microsoft, Google or Apple account, and roles come from the app's own database.

**Status:** proof of concept, stages 1 to 7 (through deployment, backups, sign-in with Microsoft, Google and Apple accounts, and the app's own second step); see [docs/plan.md](docs/plan.md) section 5.

| Document | Contents |
|---|---|
| [docs/plan.md](docs/plan.md) | Approach, technology, architecture, privacy controls, delivery stages, hosting, risks, decisions and open questions |
| [docs/requirements.md](docs/requirements.md) | Users and roles, functional and non-functional requirements, out of scope |
| [docs/data-model.md](docs/data-model.md) | Logical data model |
| [docs/research.md](docs/research.md) | Similar systems and rules, and what we took from them |
| [deploy/README.md](deploy/README.md) | Deployment (Docker Compose, Kubernetes), backups and [runbooks](deploy/runbooks/README.md) |

**No real client data** goes into this repository, its issues, its test fixtures, or any AI
tool. Development and the pilot use synthetic records only.


## Local development

Needs the .NET 10 SDK and Docker. Everything below uses synthetic data only.

```bash
# PostgreSQL 18 on localhost:5433, with the database roles from deploy/db/bootstrap.sql
docker compose -f deploy/compose/docker-compose.yml up -d db

# Run the app (applies migrations at startup); http://localhost:5037
dotnet run --project src/Mcm.CaseManager

# Fill an empty development database with synthetic users, cases and people
dotnet run --project src/Mcm.CaseManager.SyntheticData -- \
  "Host=localhost;Port=5433;Database=mcm;Username=mcm_app;Password=dev-app"

# Build and test (the tests start their own PostgreSQL container)
dotnet build Mcm.CaseManager.slnx
dotnet test Mcm.CaseManager.slnx
```

Or run the database and the app's container image together:
`docker compose -f deploy/compose/docker-compose.yml up -d --build` (app on http://localhost:8080).
`docker compose -f deploy/compose/docker-compose.yml down -v` removes the stack and its data.

The development sign-in page lists the synthetic users; it works only when `DevSignIn:Enabled`
is true and the database is marked `development` or `test`. The passwords in
`deploy/compose` and `appsettings.Development.json` are for local containers only. For a real
deployment, see [deploy/README.md](deploy/README.md).

## License

MIT; see [LICENSE](LICENSE). The repository holds code and synthetic test data only: never commit real case or client information.
