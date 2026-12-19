# Claude Usage Monitor

## Purpose
A lightweight always-on-top Windows desktop widget that shows Claude usage as visual meters:
5-hour and 7-day rate-limit utilization (polled from `api.anthropic.com/api/oauth/usage`), plus
an optional **LiteLLM Vertex spend** bar (Total Spend from a self-hosted LiteLLM proxy) and an
optional **OpenRouter spend** bar (account-wide spend + credit balance from openrouter.ai).

It also runs the PC side of **Claude Followup** (menu item, off by default): see that section.

## Tech stack
- **WPF on .NET 8** (`net8.0-windows`), C#, nullable enabled. Also uses WinForms (`NotifyIcon` tray).
- **No external NuGet packages** — everything is BCL (`System.Net.Http`, `System.Text.Json`).
- Published as a **single-file, self-contained** `win-x64` exe (`PublishSingleFile`, `SelfContained`).

## Build / run / deploy
- **Build (verify compile):** `build.cmd build ClaudeUsageMonitor.csproj -c Release`
  (`build.cmd` just shims to `%LOCALAPPDATA%\dotnet\dotnet.exe` since the SDK isn't on PATH).
- **Build + deploy + relaunch:** `buildandcopy.cmd` — publishes the single-file exe, kills the
  running `ClaudeUsageMonitor.exe`, copies it to `C:\Users\admin\OneDrive\Programs\ClaudeUsageMonitor.exe`,
  and restarts it. **Edit the copies in this repo, never the one in `OneDrive\Programs`.**
- **Tests:** standalone console projects `tests/BarColorMapTests`, `tests/OpenRouterActivityTests` and
  `tests/FollowupTests` (link production sources directly; excluded from the app build via
  `<Compile Remove="tests\**\*.cs" />`). Run one: `build.cmd run --project tests\FollowupTests`.
- **Never start the built exe to test something.** It replaces the running widget and rewrites the Run key.

## Structure
- `MainWindow.xaml(.cs)` — the widget UI, all bars, tray icon, drag/zoom, context menu, polling wiring.
- `SettingsWindow.xaml(.cs)` — settings dialog (polling interval, hover delay, startup, LiteLLM fields).
- `Services/ClaudeApiService.cs` — polls the Anthropic usage API; 401→AuthExpired, 429→backoff events.
- `Services/SpendServiceBase.cs` — abstract polling scaffolding shared by both spend meters: the
  self-rescheduling timer, `HttpClient` lifecycle, shared log file, and the `SpendError` /
  `NetworkError` events. Subclasses supply `BaseUrl`, `DefaultBaseUrl` and `PollOnceAsync`, and own
  their "updated" event (the payload shapes differ, so it does not live on the base).
- `Services/LiteLLMSpendService.cs` — polls the LiteLLM proxy for `total_spend`; `SpendWindow` enum +
  date-range/tag helpers. Lightweight (no 429 backoff); errors logged + surfaced.
- `Services/OpenRouterSpendService.cs` — polls openrouter.ai `/activity` + `/credits`;
  `OpenRouterWindow` enum and the `OpenRouterSnapshot` record.
- `Services/AppSettingsService.cs` — `settings.json` load/save in `%APPDATA%\ClaudeUsageMonitor`,
  reads the Claude OAuth token from `~/.claude/.credentials.json`, HKCU Run key for startup.
- `Services/FollowupListener.cs` — Claude Followup: waits for answers and runs the skill's script.
  `Services/FollowupProtocol.cs` — its parts without network or files (config, stream line, URL, retry delay).
- `Services/BarColorMap.cs` — reset-timer color ramp. `Models/UsageData.cs` — usage DTO + tooltips.

## Claude Followup

A reminder on the phone; Yes starts a new Claude session on this PC, which does the agreed work. This app
receives the answer, because it is always running and starts at logon.

```
create:   Claude session -> followup skill -> ntfy (holds the reminder until it is due)
remind:   ntfy -> iPhone push -> tap -> reply page
answer:   reply page -> ntfy -> THIS APP -> followup skill -> herdr-cc -> new Claude session
result:   new Claude session -> followup skill -> ntfy -> reply page + iPhone push
```

| Piece | Where |
|---|---|
| Skill `followup` | `%USERPROFILE%\.claude\skills\followup\`, repo copy `ClaudeCode\ai-toolkit\skills\followup\` |
| Token, briefs, states | `%USERPROFILE%\.claude\followup\` |
| Listener | this app: `Services/FollowupListener.cs`, menu item **Claude Followup** |
| Reply page and setup script | `ClaudeCode\helm-charts\followup` |
| ntfy | `ClaudeCode\helm-charts\ntfy` |
| herdr launcher | `ClaudeCode\herdr-launchers` (`herdr-cc`) |

- **This piece needs:** ntfy; from the skill's files `config.json` (only `ntfyUrl`, `replyTopic`, `token`) and
  `followup.ps1`. Without both, the menu item is grey.
- **Needs this piece:** the skill. Nothing else receives answers, so with this app closed or the item unticked a
  Yes waits. ntfy keeps it for 7 days.
- **What must match:** the command `followup.ps1 answer` with one message on standard input (UTF-8, no BOM), and
  those three keys. Master list for all pieces: `CLAUDE.md` of the skill. Change it there too.
- **This repo is public:** no host names, topics or tokens in code, tests or docs. They come from `config.json`.

How the listener works, and what to keep:

- One open connection that waits. **Never poll:** ntfy limits requests per address.
- **Keeps no state.** Each start reads every answer ntfy still has; the script ignores those it already handled.
  After a dropped connection it goes on after the last handled message.
- ntfy now and then refuses a valid token, so a refusal is retried like any other failure (5, 10, 20, 40, 60 s).
- The message goes to the script unread. All checks (code, time, unchanged brief) are in the script.
- The listener does not wait for the end of the script's output: a herdr that the script starts keeps the pipes
  open. A script that hangs is stopped after 5 minutes.
- `PSModulePath` is removed for the script: the value of PowerShell 7 breaks Windows PowerShell.
- Offline shows as the amber tray dot and "Followup offline" in the tray text. Log lines start with `Followup:`.

## Conventions / gotchas
- **Meters are percentages (0–100)**; the spend meter is a dollar figure rendered as a bar against a
  configurable **monthly budget** (default $500). Color thresholds are shared: orange ≥70%, red ≥90%.
- **Spend section** is on by default when a LiteLLM key exists; toggled via `Show LiteLLM Spend` menu.
  Has its own polling interval (`LiteLLMPollingIntervalSeconds`, default 120) and pause toggle
  (`Pause LiteLLM Spend` in the context menu), both independent of the Claude API polling.
  Clicking the spend bar cycles the window `Today → 7d → 30d → MTD → YTD` (`e.Handled = true` so the
  click doesn't reach the window drag/navigate handler). Selection + visibility persist in settings.
- **Window height** is sized additively in `UpdateWindowHeight()` (base 68, +12 timers, +21 LiteLLM
  spend, +18 OpenRouter) — don't reintroduce the old hardcoded 80/68. **`BaseContentHeight` (119) and
  the XAML `Window Height` are coupled by the 1.5x hover zoom**: the Window must be taller than
  `BaseContentHeight * 1.5` (119 * 1.5 = 178.5, hence `Height="240"`) or the bottom bar clips while
  zoomed. Adding a fifth bar means bumping both.
- **Zoom has two modes.** Default is hover-zoom (1.5x via `MouseEnter`/`MouseLeave`, delayed by
  `HoverZoomDelayMs`). **`AlwaysZoomed`** (bool, persisted; toggle = `Always Zoomed` context-menu
  item) pins the scale at 1.5x permanently — dragging keeps it zoomed too. The three un-zoom paths
  (`OuterBorder_MouseLeave`, `Window_MouseLeftButtonDown`, `MouseEnter`'s `_isZoomed = false`)
  each early-out on the setting; `ApplyDesiredZoom` reconciles scale + `_isZoomed` (which gates
  tooltips) when the toggle flips or at startup.
- **OpenRouter meter** (`Services/OpenRouterSpendService.cs`):
  - Requires a **management key** (openrouter.ai → Settings → Management API Keys). A normal
    `sk-or-v1-...` inference key gets **403** from both endpoints — that case has its own message
    (`"OpenRouter: management key required"`) because it is the likeliest setup mistake.
  - **`/activity` omits the in-progress UTC day entirely** — "last 30 *completed* UTC days" is
    literal, and `?date=<today>` returns **HTTP 400**. Between 20:00 Eastern and midnight there is
    therefore no bucket anywhere containing tonight's spend.
  - **HARD REQUIREMENT — STATELESS.** Every figure must come from a single poll's responses.
    No persisted baselines, no deltas against remembered values, nothing that assumes the widget
    was running earlier. The user's rule: *"you better not have any dependencies on accurate data
    being based on the app running."* Shut the app down for a week; the numbers must still be
    right on restart. An earlier design tracked `total_usage` deltas against baselines in
    settings.json — it produced an exact *Eastern* day but silently degraded whenever the app was
    off. It was removed. Do not reintroduce it.
  - **`Today` = `/keys` `usage_daily`, `MTD` = `usage_monthly`**, summed across keys. These are
    server-side counters, so they need no local state and survive any downtime.
  - **The cost of statelessness is UTC boundaries.** `usage_daily` rolls at UTC midnight, i.e.
    **20:00 Eastern** — unlike the LiteLLM bar, which is Eastern. `Description()` names the zone
    in the tooltip. An Eastern-accurate day is only obtainable by local delta tracking (breaks
    the rule) or from the private `/api/frontend/v1/private/analytics-query`, which is
    **cookie-authenticated and returns 401 to any API key**.
  - **NEVER use `total_usage - sum(buckets)`.** It looks like the in-progress UTC day and is not:
    it also counts usage older than the 30-day activity window. Verified live — that subtraction
    gave $0.8576 while the true `usage_daily` was $0.6751, a $0.18 gap of pre-window spend. A
    regression test pins this.
  - **7d / 30d are completed-day buckets PLUS `usage_daily`**, so the windows nest. Buckets dated
    today or later are excluded — `/activity` publishes only *completed* UTC days, so such a row
    would double-count against `usage_daily`.
  - **30 days of history max**, so there is no YTD stop. The cycle is Today → 7d → 30d → MTD → Bal.
  - **One poll computes every window** into an `OpenRouterSnapshot`, so clicking the bar is a pure
    re-render with no network call — do not copy the LiteLLM bar's clear-and-refetch click handler.
  - Only `usage` is summed from activity rows; `byok_usage_inference` is excluded on purpose (billed
    by the upstream provider, not out of OpenRouter credits).
  - The `Bal` stop fills with credits **consumed** so "more fill = more spent" stays consistent with
    every other bar. `total_credits <= 0` (pay-as-you-go) falls back to showing lifetime usage flat.
  - Requests use **absolute** URLs: `SpendServiceBase.EnsureHttpClient` trims the trailing slash off
    the base address, which would make a relative `credits` resolve against `/api/` and lose `/v1`.
- All three API services and the Followup listener log to the shared `%APPDATA%\ClaudeUsageMonitor\log.txt` (auto-truncated at 1 MB).
- The LiteLLM key is stored in plaintext in `settings.json` (home-lab, single-user). Read via
  `PasswordBox.Password` in the settings dialog (WPF `PasswordBox` can't be data-bound).
- **Spend / timezone (hybrid, Eastern day boundaries):** LiteLLM's daily-activity tables are
  whole-**UTC**-day buckets; the `timezone` param on `/user/daily/activity/aggregated` is **ignored
  server-side** (verified in v1.91.2 `common_daily_activity._adjust_dates_for_timezone`, a documented
  pass-through), and the container `TZ` can't move it either (`startTime` is forced to UTC before
  bucketing). So `LiteLLMSpendService`:
  - **Today / 7d** → sum granular per-request rows from `GET /spend/logs/ui?start_date&end_date&page&page_size`
    whose UTC instants fall in the **Eastern** window (`page_size` **caps at 100** → paginate on
    `total_pages`; envelope `total` is a row count, not spend — sum `data[].spend`). Exact Eastern.
  - **30d / MTD / YTD** → keep `GET /user/daily/activity/aggregated` → `metadata.total_spend` (UTC
    buckets; a few boundary hours are negligible on a monthly/yearly total, and it avoids paginating
    thousands of fat rows each poll).
  - **`end_date` = max(Eastern today, UTC today)** (fixed 2026-10-14). With end = Eastern today,
    from 20:00 ET to midnight every new request sat in tomorrow's UTC bucket, so MTD/30d/YTD froze
    each evening (noticed the night of the litellm-vertex k3s cutover, which was NOT the cause).
  - Eastern is pinned via `TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time")` (auto EST/EDT),
    not the machine's local zone.

## Notes migrated from the agent memory store (2026-09-16)

Moved here so these facts live with the repo they describe. Some overlap
with sections above; where they disagree, the section above is newer.

### claude usage monitor openrouter meter

The OpenRouter spend bar in `C:\Users\admin\OneDrive\ClaudeCode\claude-usage-monitor`
(added 2026-08-31). Three things that cost real time:

- **Management key, not an inference key.** `/api/v1/credits` and `/api/v1/activity` both 403 a
  normal `sk-or-v1-...` key ("Only management keys can perform this operation"). Created at
  openrouter.ai → Settings → Management API Keys.
- **`/activity` returns `"date": "2026-08-31 00:00:00"` — a midnight TIMESTAMP, not a bare date.**
  `DateOnly.TryParse` rejects the time component and returns false, so a naive parser skips every
  row and all four windows read **$0.00 while the credit balance looks perfectly fine**. That
  asymmetry is the tell. Parse with `DateTime.TryParse` + `DateOnly.FromDateTime` as a fallback.
  7d/30d/MTD are anchored on the Eastern date — see `feedback_date_windows_anchor_eastern_not_utc`.
- **`/activity` omits the in-progress UTC day** ("last 30 *completed* UTC days" is literal;
  `?date=<today>` returns HTTP 400). So from 20:00 ET to midnight NO bucket holds tonight's spend,
  and on the 1st of a month none holds the month's — MTD read $0.00 all day.
- **`Today` = `/keys` `usage_daily`, `MTD` = `usage_monthly`** (summed across keys; needs the
  management key). Server-side counters = STATELESS, correct after any downtime. The user's rule:
  *"you better not have any dependencies on accurate data being based on the app running."*
  A baseline/delta design gave an exact EASTERN day but degraded whenever the app was off; it was
  removed. Cost of the trade: these counters are UTC, so the day rolls at 20:00 ET.
  An exact Eastern day needs `/api/frontend/v1/private/analytics-query` — **cookie-auth, 401s any
  API key** ("No cookie auth credentials found").
- **NEVER `total_usage - sum(buckets)`** to infer the current day: it also counts usage older than
  the 30-day window. Measured live at a $0.18 error ($0.8576 vs true `usage_daily` $0.6751).
- **`buildandcopy.cmd` has NO `pause`** — do not apply the ai-commit `< nul` habit
  (`feedback_deploy_cmd_pause` is about a *different* script). Here `< nul` breaks its
  `timeout /t 1 /nobreak` ("Input redirection is not supported"). It publishes a single-file
  self-contained exe (slow — minutes, and it retries publish once without `--no-restore`), then
  `taskkill`s the running exe, copies to `OneDrive\Programs\`, and relaunches. Run it in the
  background and do NOT pipe it through `tail`/`head` — that buffers all output so it looks hung.

Pure parsing lives in `Services/OpenRouterActivity.cs` (linked into `tests/OpenRouterActivityTests`,
same arrangement as `BarColorMap`); HTTP lives in `Services/OpenRouterSpendService.cs`; both spend
services share `Services/SpendServiceBase.cs`.
