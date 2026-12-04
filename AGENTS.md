# Cellar Project Guidelines

Local Android file manager and Mac menu bar app (`cellar.py` Python stdlib server on `127.0.0.1:8765` driving phones via `adb`, `ui.html` vanilla HTML/CSS/JS frontend with no build step, and `mac/Cellar.swift` native wrapper).

## Architecture
- `cellar.py` — HTTP + WebDAV server, job queue (`transfer` / `phone` lanes), wireless pairing, thumbnails, backups, sync, scrcpy mirror/camera/clipboard, and notification polling. All `/api/*` routes require `X-Token` (or `t=`). `/dav` checks `Host` and `Origin`.
- `ui.html` — Single-file UI with six CSS-token themes (`--bg`, `--panel`, `--text`, `--muted`, `--line`, `--hover`, `--accent`), two-pane mode (`P2`), drag-and-drop, transfers, and hash routes (`#:home`, `#:settings`, `#:notifications`, etc.).
- `mac/Cellar.swift` + `mac/build-app.sh` — Menu bar app (`NSGlassEffectView` / `NSVisualEffectView`), menu bar file drop, Local Network Bonjour discovery, and ad-hoc signing. `mac/make-dmg.sh` builds universal release DMGs (CI via `.github/workflows/release.yml`).
- `brand/` — Brand spec (`brand/BRAND.md`) and generator (`brand/make_brand.py`).
- `docs/` — GitHub Pages site (`docs/index.html`).
- `tests/` — `api_test.py`, `e2e.js` (Playwright), and `fakebin/` adb mocks.

## Critical Safety & Test Rules
- **Never run `tests/setup_fake_phone.py`, `tests/reset.py`, or `tests/run_all.sh` on a personal Mac** — they write to `/storage` and delete `~/Downloads/Cellar`. GitHub Actions (`.github/workflows/tests.yml`) runs them in an isolated Linux container.
- Use `make check` for safe local syntax/type checks, and `make dev` to launch an isolated UI test server on port `8790` (with device watcher disabled; shares `~/.cellar.json`, so avoid changing settings there).
- Add or update fakebin mocks and tests in `tests/` whenever adding phone or UI features. Note any device-only paths that fakebin cannot prove (real SMS permissions, `sm list-volumes`, scrcpy camera, Swift app bundle).

## UI, Copy & Accessibility Standards
- Follow `brand/BRAND.md` voice: plain verbs, sentence case, zero dev jargon, actionable errors that explain how to fix the problem.
- Accessibility: selected rows need a visible marker (checkmark + outline, not just a pale fill — WCAG 1.4.11) and clear focus rings.
- Keep `html.in-app.glass` intact for sidebar translucency; never name a root container class `app` (conflicts with the `.app` grid).

## macOS Integration Invariants
- **WebDAV / Finder:** Mounted at `~/Library/Application Support/Cellar/Finder/<name>`. The Mac app unmounts before stopping the server on quit; never unmount WebDAV from inside server shutdown (causes deadlock).
- **Local Network:** Keep `NSLocalNetworkUsageDescription` and `NSBonjourServices` in `mac/build-app.sh` (`_adb-tls-connect._tcp`) so wireless adb works.
- **Scrcpy camera tilt:** `dumpsys sensorservice` sleeps when screen is off (`KEYCODE_WAKEUP` wakes it); camera orientation restarts scrcpy cleanly.

## Workflow
- Keep active local session state in `PROGRESS.md` (untracked in git).
- Use `Makefile` targets (`make dev`, `make build`, `make install`, `make check`, `make clean`) for common local tasks.
