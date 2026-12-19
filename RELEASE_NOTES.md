# Inkwell v1.1.1

**Release date:** 2026-12-14
**Built and tested on:** .NET 10.0.16 (Inkwell runs on the .NET runtime on your server: keep it at this patch level or newer, see "Keeping .NET patched" in the README)
**Type:** Security and fix release (schema additions apply on startup; existing sites keep their layout, theme, content and settings; a few behaviours change on upgrade, see Upgrade notes)

**Close what v1.1.0 left open.** This release replaces the image library whose advisories v1.1.0 had to
accept, fixes a long list of security faults (several found by a full end-to-end and penetration test), makes posts by
every writer appear on a multi-author site, and makes public pages ask the database far less.
**Upgrade every install:** in every earlier release anyone could create an Admin account on an installed
site through the setup wizard's own actions.

## Highlights

### 🔒 Security

- **The setup wizard can no longer create an account on an installed site.** After upgrading, review
  Admin → Users for an Admin you do not recognise (username `admin`, display name `Administrator`).
- **Post and page bodies from anyone but an Admin are cleaned before they are stored**, so a writer can
  no longer save a script that runs in an administrator's browser.
- **Emailed links use the site's own address**, never the Host header a request chose, so a forged
  "forgot password" request cannot send a real reset link pointing at someone else's domain.
- **"Sign out" ends the sign-in on the server**, a Desk sign-in lasts eight hours from the last activity
  as documented and at most 30 days, and changing your email or password needs your current password.
- **Wrong two-factor codes count against the account**, sign-in no longer reveals which addresses have
  accounts, and a site always keeps one active Admin.
- **The firewall reads proxy headers from the end your own proxies wrote**, with a new setting for how
  many proxies sit in front of the site.
- **Imports are safer:** pictures named in an imported file cannot reach your server's own network, and
  a small ZIP can no longer unpack into gigabytes of memory.
- **Docker** no longer connects to SQL Server as `sa`, and no longer copies a local settings file into
  the image.

### 🖼️ A new image library

- **SkiaSharp (MIT, no licence key) replaces ImageSharp**, and the six advisories v1.1.0 accepted go with
  it. Only JPEG, PNG, GIF, WebP and BMP are opened, decided from the file's first bytes.
- **Camera photos are stored upright, animated GIFs stay animated, a damaged picture is refused**, and
  social cards are drawn with Inkwell's own fonts on every server.

### ✍️ Multi-author sites

- **Posts by Authors and Editors now appear in every listing**: home, category, tag and series pages,
  the feed, the sitemap and `llms-full.txt`. Categories, tags and series are one set for the whole site,
  managed by Admins and Editors.
- **Authors moderate only the comments on their own posts.**

### ⚡ Faster and lighter

- **Public pages ask the database far less**: on a sample site the home page went from 27 database
  commands to 12 and a post page from 28 to 15. Four new indexes speed up the content tables.
- **Searches are limited to 30 a minute per address**, and "not found" errors are recorded in batches,
  so a scanner can no longer keep the database busy.

### 🛠️ Running the site

- **Automatic backups** (`Backups:EveryDays`) and an **optional redirect from HTTP to HTTPS**
  (`Security:HttpsRedirect`), both off until you set them.
- **AI crawlers grouped by what they are for** in Admin → AI Crawlers and `robots.txt`: AI search,
  pages a person asked an assistant to read, training and advertising. The crawler list matches what the
  operators published in December 2026, and visits from Anthropic, Amazon, DuckDuckGo and more Google
  agents are checked against the addresses those operators publish.
- **The importer's warnings appear before you import**, and Ghost imports no longer leave
  `__GHOST_URL__` in posts.
- **Editor fixes:** preview links open the post, editing a title no longer moves a published post's
  address, "Save Draft" on a live post asks first, and a refused save keeps your categories and tags.
- **A post keeps its categories and tags:** an API update that leaves them out no longer removes them,
  and a save naming a category that no longer exists is refused before anything changes.
- **IndexNow sends the pages that list a post** (home, its category archives and indexable tag
  archives, and any an edit took it out of), and scheduled posts are sent when they go live (needs
  `CanonicalHost`).

### 📖 Reading

- **Every reader page follows the chosen preset**, dark ones included: headers and footers in all
  styles, post and CMS pages, author and series pages, home layouts, sidebars and the 410 page. On a
  dark header the site logo sits on a small light plate.
- **Post and CMS pages line up in one column with a sidebar** on wide screens ("At a glance" and
  "On this page" beside the text); wide tables scroll instead of squeezing.
- **Readable text in every reader preset:** dates, bylines, captions and links reach 4.5:1 contrast in
  all sixteen presets, in both colour schemes, checked in a real browser on all 20 home layouts.

## Upgrade notes

- **Update the server's .NET runtime to 10.0.16 or later.** Microsoft's 10.0.16 (2026-12-08) is a
  security release. The Dashboard warns on 10.0.15 or older. Docker images pick it up when rebuilt.
- **Set `CanonicalHost` before upgrading a production site** (or list your hosts in `AllowedHosts`). A
  production site with neither sends no password-reset, newsletter-confirmation or comment email until
  one is set, and the Dashboard says so. The Docker setup already sets it. With IndexNow on, scheduled
  posts are sent only when `CanonicalHost` is set.
- **Docker: set `MSSQL_APP_PASSWORD` in `.env` before upgrading** (see `.env.example`); `docker compose
  up` stops with a message until it is set. Rebuild any image that was built from a folder containing
  `Blog.Web/appsettings.json`, and treat the secrets in a shared image as disclosed.
- **Review Admin → Users** for an Admin account you do not recognise (see Security above).
- **If you trust proxy headers and have more than one proxy in front** (for example a CDN and a local
  reverse proxy), set Admin → Security → **Proxies in front of the site** to match.
- **Schema changes apply on startup.** One new table (`EndedSessions`) and four new indexes, and on a
  self-hosted site categories, tags and series created by other accounts move to the site owner. To
  apply them by hand, run the dated `DBScripts/2026-11-29_*.sql` and `DBScripts/2026-12-13_*.sql`
  files in name order; each is safe to re-run. `DBScripts/init.sql` builds the complete schema on an
  empty database (verified before this release by a `sys.columns` diff in both directions and in order).
- **If some tables show under a schema other than `dbo`** (for example `[youruser].[Series]`), your
  host gave the database user another default schema. From this release every table is created in
  `dbo`. Move existing ones with `ALTER SCHEMA dbo TRANSFER <schema>.<table>;` and run
  `ALTER USER <user> WITH DEFAULT_SCHEMA = dbo;` once; take a backup first.
- **Existing posts are not rewritten** by the new body cleaning. On a multi-author site, review posts
  written by non-administrators, or open and save them once.
- **Sign-ins made before upgrading keep their normal expiry**; "Sign out everywhere else" still ends
  them at once. After that, every Desk sign-in lasts at most 30 days.
- **On a self-hosted site, Authors no longer manage categories, tags and series.** They still choose
  categories and type tags on their own posts.
- **The home page meta description is now your own site description** from Settings. If you relied on
  the old wording, put the sentence you want there.
- **If you deploy by copying files,** delete `wwwroot/lib/bootstrap`, `wwwroot/lib/jquery`,
  `wwwroot/lib/jquery-validation`, `wwwroot/lib/jquery-validation-unobtrusive` and
  `wwwroot/css/theme-standard.css` from the server: a copy adds files, it never removes them.
- **`?width=` and `?height=` on a picture address no longer resize it**; the original picture is served.
  No page, theme or feed used them.
- **New settings are off or unchanged by default:** the HTTPS redirect, automatic backups, and
  `ReCaptcha:WhenUnavailable` (accepts the form when Google cannot be reached, as before).
- **Docker: new installs run SQL Server Express** with a 1024 MB memory limit; an existing database
  volume keeps its edition.
- **Backward-compatible otherwise.** Layouts, presets and existing settings are unchanged.

See [`CHANGELOG.md`](CHANGELOG.md) for the complete list.
