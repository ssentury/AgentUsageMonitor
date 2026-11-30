# Taskbar indicator

`taskbar/` builds `AgentUsageTaskbar.exe`, a small WinForms (.NET Framework 4.8)
program that embeds a transparent layered window **inside** the Windows taskbar
(`Shell_TrayWnd`). Because it is part of the taskbar, it is never covered by the
taskbar or by other windows the way a floating popup is. Windows 11 only.

`scripts\Start-Taskbar.ps1` rebuilds the executable when any source file is newer,
then starts it. `Ensure-Monitor.ps1` calls it automatically.

## What it shows

Up to two rows, one per provider picked at the top of the right-click menu
(Claude, Codex, AGY) on the card's menu page. Until something is picked, the first two providers with
usage in the last 30 days are shown. The choice is saved as `providers` in
`taskbar.json` (see below).

| Column | Meaning |
| --- | --- |
| `●` | Green while the agent recorded usage in the last 90 seconds |
| `$0.30/30s` | API-equivalent USD over the trailing 30 seconds |
| `오늘 $6.29` | API-equivalent USD since local midnight (`+` = some models have no price) |
| `5h 42%` / `7d 18%` | Plan usage windows; yellow from 60%, red from 80% |
| yellow `●` + dimmed values, or `CLI 로그인 필요` | Plan usage stopped updating because the CLI login expired (the last values stay dimmed; the text appears when there are none yet). Claude: run `claude` once in a terminal, or `claude auth login` after ~30 days without CLI use. AGY renews itself by running `agy models` (unless that is switched off in the menu); this only shows when that fails |

- Hover: a card with one gauge per plan window (`5h`, `7d`, or `30d`). It stays open while
  the pointer is on it and closes 0.3 s after the pointer leaves both the band and the card.
  A tick on each bar marks even pace for the elapsed window, a lighter tail shows the last
  10 minutes, and the 5h gauge warns when the current rate would hit the limit before reset.
  - The chevron next to a provider's name unfolds its other windows: Claude's extra usage
    and model windows such as `7d Fable` or `7d Opus` (only those the plan reports), AGY's
    Claude/GPT group. The choice is saved as `expanded` in `taskbar.json`.
  - Codex shows only the windows from its newest log entry, so a window from an earlier
    plan (free has `30d`, Plus `5h`/`7d`, Pro `7d`) does not linger.
  - **지금 새로고침** (bottom left): rescan logs and re-query plan usage. The status dot
    turns into a spinner and the old values are dimmed until the service answers.
  - **메뉴** (bottom right): the card slides left to the menu page, and **‹ 메뉴** slides
    it back. The menu holds the provider picker (at most two checked; uncheck one to pick
    another), dashboard, model prices, start service, the AGY login auto-renew switch
    (on by default; saved by the service in `settings.json`), and exit indicator.
- Right click: opens the card on its menu page.
- When the service is unreachable for five seconds the band shows *서비스 꺼짐*.

The indicator polls `GET /api/taskbar` once per second; a manual refresh calls
`POST /api/refresh`, which waits (up to 20 s) for the rescan and plan usage queries. The AGY
auto-renew switch calls `PUT /api/settings`. Text color follows the
Windows light/dark setting.
The band uses the visible strip below the working-area boundary, so compact
taskbars do not hide the first row behind maximized windows. Fonts and gauges fit
the available height and are rendered in pixels at the current monitor scale.

## Placement

With centered taskbar icons (the Windows 11 default) the band sits at the left
edge, shifted right when the Widgets button is enabled. With left-aligned icons it
sits just left of the notification area. To override, create
`%USERPROFILE%\.agent-usage-monitor\taskbar.json`:

```json
{ "offsetX": 240, "providers": ["claude", "agy"] }
```

`offsetX` is in logical pixels from the taskbar's left edge. `providers` is written
by the right-click picker. Restart the indicator
(`Start-Taskbar.ps1 -Restart`) after editing.

If Explorer restarts, the indicator re-attaches within two seconds. Errors are
logged to `%LOCALAPPDATA%\AgentUsageMonitor\taskbar-error.log`.
