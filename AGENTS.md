# Tenant Manager — Agent Spec

## Project & Scope
Local-first desktop app for property owners to manage rooms, tenants, rental contracts (including storing PDF file contents in the database), and monthly payments.
- **Stack:** .NET 10 (C#), Avalonia v12.0.4, SQLite (SQLitePCLRaw 3.50.3 / EF Core Sqlite 10.0.x), xUnit.
- **Strictly Out of Scope:** Cloud sync, HTTP API/backend, auth/login, CRM, digital signatures, Unit of Work, generic repositories, entity navigation properties.
- **Technical memory:** `docs/memory.md` describes how the code works today, by topic. Read the relevant parts before any task (rule 1) and keep them true after a change (rule 15).

## Architecture & Data Rules
1. **Mandatory memory context:** At the beginning of any task, read "Avisos generales" and the sections of `docs/memory.md` about your topic. Search by class or feature if the section is not obvious, and widen the search when evidence is missing or contradictory. Do not assume context without checking it. Agents of the team in `.claude/agents/` use the excerpts supplied in their assignment and search only for what is missing.
2. **DB Context:** Use `AppDbContext` directly per ViewModel (no DI container). 
3. **Schema updates:** Use EF Core Migrations. Generate new migrations when entities change and apply them automatically on startup using `db.Database.Migrate()`.
4. **UI:** Preserve ViewModel-per-tab pattern in `MainWindow.axaml`. Default to `x:CompileBindings="False"`.
5. **Testing:** Domain tests use strictly in-memory SQLite (`SqliteConnection("Data Source=:memory:")`). No UI automation.
6. **Zero-Leak Policy:** NEVER commit PII (names/contacts), local DB files (`.db*`, `.sqlite*`), real contract documents, or `bin`/`obj` folders.
7. **Commits:** Do NOT create commits or push code automatically without asking for explicit user validation and approval first, or unless explicitly requested by the user. All commit messages must be written in English and must be highly detailed, listing key files changed, the purpose of the changes, classes modified, test suites added, and implementation achievements.
8. **Documentos y Planes:** Cualquier plan de implementación, especificación (`*_plan.md`, `*_spec.md`) o archivo generado para revisión humana DEBE guardarse SIEMPRE dentro de la carpeta `docs/specs/` (no en la raíz ni en los artefactos temporales).
9. **Core library:** All reusable application/domain logic that is not purely UI-specific must live in `TenantManager.Core`. This includes: business rules, prompt builders, intent parsers, tenant matching, deterministic answer generation, data-query services, AI request/response DTOs, and AI conversation context. The Avalonia app (`TenantManager.App`) must stay focused on UI, ViewModels, Views, XAML styling, app startup, and UI-specific composition. `TenantManager.Core` must NOT reference Avalonia or any UI framework. Future web/mobile frontends must be able to reuse Core logic without changes.

## Validation Pipeline
Run after changes:
```bash
dotnet build src/TenantManager.App/TenantManager.App.csproj && dotnet test
git status -s
git ls-files | grep -E '(/bin/|/obj/|\.(db|db-shm|db-wal|sqlite|sqlite3)$)' || true
```

## Specification Tracking and Commits

9. **Spec files are repository artifacts:** Hard-spec (`*.hard-spec.md`) and Gherkin (`*.gherkin.md`) files under `docs/specs/` are first-class repository artifacts and must always be tracked by Git. They must never be left untracked after the corresponding feature work.
10. **Spec + implementation commits:** When a feature changes behavior, its hard-spec and Gherkin must be updated and included in the same commit, or in a clearly preceding specification commit. Implementation commits must not silently omit relevant spec changes.
11. **Check for untracked specs before committing:** Agents must run `git status --short` and check for untracked `docs/specs/` files before creating any commit. Untracked spec files must be staged and included.
12. **Detailed commit messages in English:** All commit messages must be highly detailed (describing modified classes, added test suites, resolved warnings, and implementation phase achievements) and must be written in English.
13. **AI query planning in Core:** AI query planning logic, QueryPlan models, the semantic query catalog, query validators, query executors, domain semantic resolvers, and answer formatters must all reside in `TenantManager.Core` with no Avalonia dependency.

14. Agent must never create commits without user request
15. **Mandatory memory update:** When a change affects something `docs/memory.md` says, or adds a rule or pitfall that the code does not make obvious, update the matching section in the same change. Correct or replace the existing text. Do not add dated entries, file lists or test results: that history belongs in the commit message, and requirements belong in `docs/specs/`.
