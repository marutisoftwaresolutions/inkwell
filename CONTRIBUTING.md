# Contributing to Inkwell

Thanks for your interest. Bug reports, fixes, documentation improvements and well-scoped features are welcome.

## Before you start

- **Bugs:** open an issue using the bug report template. Include the Inkwell version, how you run it (Docker Compose, `dotnet run`, IIS) and the exact steps.
- **Features:** open an issue first so we can agree on scope before you write code. Small, focused changes are merged fastest.
- **Questions:** use [Discussions](https://github.com/marutisoftwaresolutions/inkwell/discussions), not Issues.
- **Security problems:** do not open an issue. See [SECURITY.md](SECURITY.md).

## Development setup

Prerequisites: the .NET 10 SDK and SQL Server 2019+ (Express, Developer or LocalDB), or Docker.

```bash
git clone https://github.com/marutisoftwaresolutions/inkwell.git
cd inkwell
cp Blog.Web/appsettings.example.json Blog.Web/appsettings.json   # set your connection string
dotnet build
dotnet test Blog.Tests/Blog.Tests.csproj
dotnet run --project Blog.Web
```

Integration tests that render pages need a reachable database and skip themselves when there is none.

Tests never send mail through the SMTP server in your `appsettings.json`: every test host sees outgoing mail as not set up, and tests that check mail record it instead. To let them use your server on purpose, set `INKWELL_TEST_REAL_MAIL=1`.

### Check reader colours in a real browser

If you change a reader view, `inkwell.css` or a preset, run the browser contrast check. It hosts the app on a local port, opens the home page, a post, a page, a category, an author page, the series list and the 404 page in headless Edge or Chrome, and measures every piece of text against what is behind it in every preset, light and dark (WCAG AA). It reads your database but never writes to it, and it checks the layouts your site has selected in Admin → Theme. It is off by default:

```bash
# bash; in PowerShell use  $env:INKWELL_BROWSER_TESTS = "1"
export INKWELL_BROWSER_TESTS=1     # optional: INKWELL_BROWSER=/path/to/chrome when it is not in the usual place
dotnet test Blog.Tests/Blog.Tests.csproj --filter ReaderContrastBrowserTests
```

### Run the tests without your local settings

`Blog.Web/appsettings.json` is yours and never in the repository, so a test can pass on your machine only because of something in that file (a signing key, a mail server) and then fail on the build server. Before you open a pull request, run the suite once the way the build server does, with your settings files left out:

```bash
# bash; in PowerShell use  $env:INKWELL_TEST_REPOSITORY_SETTINGS = "1"
export INKWELL_TEST_REPOSITORY_SETTINGS=1
dotnet test Blog.Tests/Blog.Tests.csproj
```

With that variable set, no test host reads `appsettings.json` or `appsettings.Development.json`; configuration comes from environment variables only. On its own that is the no-database run: every database-backed test skips and the rest must pass. To run the database-backed tests as well, point the suite at a database built from `DBScripts/init.sql` and `Blog.Tests/Fixtures/ci-seed.sql` and give the API a throwaway signing key, as `.github/workflows/build-and-test.yml` does:

```bash
export ConnectionStrings__DefaultConnection="Server=localhost;Database=inkwell_ci;Trusted_Connection=True;TrustServerCertificate=True;"
export Jwt__Key="any-throwaway-value-of-64-characters-or-more-0123456789abcdefghijklmnop"
export Jwt__Issuer="inkwell-ci.invalid"
export Jwt__Audience="inkwell-ci.invalid"
```

### Check packages for known vulnerabilities

```bash
dotnet list Blog.Tests/Blog.Tests.csproj package --vulnerable --include-transitive
```

The `nuget.config` at the repository root points every restore at the nuget.org v3 feed, which is the one that carries advisory data, so this gives the same answer on your machine as on the build server. An advisory the project has looked at and accepted is listed, with the reason, in `.github/accepted-advisories.txt`; the build fails on any other.

## Project layout

| Project | Purpose |
|---|---|
| `Blog.Core` | Domain types, interfaces and pure services. No ASP.NET, no Dapper. |
| `Blog.Infrastructure` | Dapper repositories, `MigrationService`, dependency registration. |
| `Blog.Web` | Controllers, views, middleware, background jobs. |
| `Blog.Tests` | xUnit unit, source-scanning and render tests. |

Dependencies point one way: Web → Infrastructure → Core.

## Rules a pull request must follow

1. **Tests.** A fix ships with the test that would have caught it; a feature ships with tests for its logic. `dotnet test` must pass.
2. **Database changes** land in three places in the same PR: a dated, idempotent script in `DBScripts/YYYY-MM-DD_description.sql`, the matching step in `Blog.Infrastructure/Data/MigrationService.cs`, and `DBScripts/init.sql` so a fresh install is complete.
3. **Docs follow code.** If behaviour, setup or configuration changes, update `README.md` and add a line under `## [Unreleased]` in `CHANGELOG.md`.
4. **Admin write actions** are protected (`[Authorize]`, `[ValidateAntiForgeryToken]`) and recorded through `AuditService`.
5. **Time is UTC** in code and SQL. **Secrets** go through ASP.NET Data Protection. **Optional subsystems fail open**: the firewall, analytics, email or a background job must never turn a page into a 500.
6. **No new runtime dependencies** without discussing it in the issue first. Inkwell self-hosts every asset and calls no third-party script.
7. **Nothing tenant-specific** is hard-coded: site name, domain, topics and copy come from settings.

## Pull request checklist

- [ ] One change per PR, with a title that says what changed for the user.
- [ ] `dotnet build` and `dotnet test Blog.Tests/Blog.Tests.csproj` pass locally.
- [ ] Schema change: dated script + `MigrationService` + `init.sql`.
- [ ] `README.md` and `CHANGELOG.md` `[Unreleased]` updated where behaviour changed.
- [ ] No credentials, uploads or local settings files are included.

## Code style

Follow the surrounding code. Four-space indentation, explicit SQL with parameters, short methods, and comments that say why rather than what. Run `dotnet format` on the files you touched if in doubt.

## License

By contributing you agree that your contribution is licensed under the [MIT License](LICENSE).
