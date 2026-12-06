# Weekly maintenance runbook

Scheduled for **Sunday 01:00 UTC** — one hour after the production scrape at
00:00 UTC (12:00 Sunday in Sydney during daylight saving, 11:00 in winter).

The backend repository is `~/repos/spyglass`; the frontend is
`~/repos/spyglass-frontend`. The production container runs in UTC. Do not change
the scrape schedule or production data as part of maintenance.

## Rules

- The gate is **local and read-only**: install, lint, test, build. It must never
  write to production MongoDB, call a production write endpoint, or deploy.
- Never call `POST /api/link`; it deletes all links before scraping. Never
  restart the production service outside the release step below.
- Release only after the gate is green. Deploy at most one candidate at a time.
- Never print, commit, or paste secrets. Load Cloudflare credentials only with
  `source "$HOME/repos/dotfiles/zsh/secrets.zsh"`.
- If the frontend repo, package caches, NuGet cache, or Podman are inaccessible,
  stop and report instead of running a partial gate.
- Stop when the gate is green and the release/canary are verified, or when a
  genuine blocker is reached. Do not keep retrying the same failure without
  progress.

## 1. Set up the run folder

Use a UTC date so it matches the production scrape:

```bash
RUN_DIR="/tmp/spyglass-maintenance/$(date -u +%F)"
mkdir -p "$RUN_DIR"
```

Keep logs and the final report in `$RUN_DIR`.

## 2. Verify the Sunday scrape (read-only)

The production scraper deletes all existing links and then repopulates the
collection. Never trigger it manually while diagnosing.

```bash
ssh -o BatchMode=yes -o ConnectTimeout=10 cyc@100.73.151.89 \
  'journalctl --user -u spyglass.service --since "6 hours ago" --no-pager' \
  > "$RUN_DIR/scrape.log" 2>&1 || true

grep -E 'Starting scheduled scrape|Successfully scraped and saved|Error occurred during scheduled scrape|Next scrape scheduled' \
  "$RUN_DIR/scrape.log" | tail -20
```

Record:

- the start line;
- the latest `Successfully scraped and saved <N> links` line and `N`;
- any scrape error.

If SSH is unavailable, record that and continue with the local gate. If the
scrape failed, diagnose read-only (logs, service status, network) and record
the evidence. Do **not** trigger a new scrape.

## 3. Run the baseline gate

```bash
cd "$HOME/repos/spyglass"
./scripts/maintenance-gate.sh 2>&1 | tee "$RUN_DIR/gate-baseline.log"
```

The gate runs:

- frontend frozen install, lint, tests, production build;
- backend restore, build, tests.

If the baseline is red, fix the local cause and rerun **before** updating
anything. Do not deploy while the gate is red.

## 4. Update dependencies

Do this only after a green baseline.

### Frontend

```bash
cd "$HOME/repos/spyglass-frontend"
npx --yes pnpm@10 outdated --format json > "$RUN_DIR/frontend-outdated.json" 2>&1 || true
npx --yes pnpm@10 audit --audit-level high > "$RUN_DIR/frontend-audit.txt" 2>&1 || true
```

Take **every** update, major included. Do not stop at the existing semver
ranges and do not skip a major because it needs source changes; fixing those
changes is part of the run.

Update one package at a time where practical:

```bash
npx --yes pnpm@10 update --latest <package>
```

Run the full gate after each package update. If a set of packages must move
together (for example a framework and its plugins), update the set and gate it
as one change. If an update breaks the build, tests, or lint, fix the
code/config and rerun. Do not revert or skip the update merely to get a green
gate.

### Backend

```bash
cd "$HOME/repos/spyglass"
dotnet list package --outdated --include-transitive > "$RUN_DIR/backend-outdated.txt" 2>&1 || true
dotnet list spyglass-backend.Tests package --outdated --include-transitive > "$RUN_DIR/backend-tests-outdated.txt" 2>&1 || true
dotnet list package --vulnerable --include-transitive > "$RUN_DIR/backend-vulnerable.txt" 2>&1 || true
dotnet list spyglass-backend.Tests package --vulnerable --include-transitive >> "$RUN_DIR/backend-vulnerable.txt" 2>&1 || true
```

Take **every** update, major included. Update one package at a time:

```bash
dotnet add <project> package <id>
```

Leaving off `--version` takes the latest stable version, including a major. Run
the full gate after each package update. If a set of packages must move together
(for example ASP.NET Core packages), update the set and gate it as one change.

If a major requires a newer target framework, upgrade the project TFM and the
matching Dockerfile SDK/runtime images, install the required SDK if needed, and
gate the change. If a test package requires a test-framework migration (for
example xunit v3), perform the migration and update the tests. Do not skip the
package because it needs a TFM or source change.

For an outdated transitive package, update the direct package that pulls it in,
or add a direct reference to the fixed version if that is the only safe option.
Check the test project too; it has its own package set.

Both projects should report no vulnerable packages.

## 5. Re-run the gate and repair

```bash
cd "$HOME/repos/spyglass"
./scripts/maintenance-gate.sh 2>&1 | tee "$RUN_DIR/gate-final.log"
```

If red, diagnose the actual failure, make local fixes, and rerun. Fixing
breakage caused by an update is expected. Do not downgrade or skip the update
merely to make the gate green; only revert when the update is genuinely
impossible, and record the exact reason.

Stop when:

- the gate is green;
- the same failure persists with no new information or progress.

If stopped red, do not commit, push, or deploy. Save the logs and report.

## 6. Release, only if green and there are changes

Check each repo:

```bash
cd "$HOME/repos/spyglass-frontend" && git status --short && git diff --check
cd "$HOME/repos/spyglass" && git status --short && git diff --check
```

Scan the diff for secrets and unintended production data:

```bash
git diff | grep -iE 'CLOUDFLARE_API_TOKEN|cfut_|MONGO_CONNECTION_STRING' && {
  echo "Possible secret in diff; stopping"; exit 1;
}
```

Stage only intended source and lockfile changes. Never commit `.env`, logs,
`bin/`, `obj/`, or `node_modules/`.

Commit and push each changed repo:

```bash
git add <intended files>
git commit -m "chore: weekly dependency maintenance $(date -u +%F)"
git push
```

### Deploy frontend

Pushing a frontend commit triggers `.github/workflows/deploy.yml`. Do not run
Wrangler manually.

```bash
gh run list --repo Cyclone1070/spyglass-frontend --workflow deploy.yml --limit 1
```

If the workflow is red, treat it as a release blocker and do not deploy manually.

### Deploy backend, only if backend files changed

```bash
cd "$HOME/repos/spyglass"
podman build --platform linux/amd64 \
  -t docker.io/cyclone1070/spyglass-backend:hoangmai .
podman save docker.io/cyclone1070/spyglass-backend:hoangmai \
  | ssh cyc@100.73.151.89 'podman load'
ssh cyc@100.73.151.89 'systemctl --user restart spyglass.service'
```

This is the only step allowed to restart production. If the build or load fails,
stop before restarting anything. The backend `.dockerignore` excludes `.env`,
tests, and local build output; do not remove those exclusions.

## 7. Canary (read-only)

```bash
curl -fsS -o /dev/null -w 'frontend %{http_code}\n' https://spyglass.hoangmai.dev/
curl -fsS -o /dev/null -w 'api %{http_code}\n' \
  'https://api-spyglass.hoangmai.dev/api/search?q=firefox'
curl -fsS -o /dev/null -w 'favicon %{http_code}\n' \
  'https://spyglass.hoangmai.dev/favicon.svg?v=20261125'
```

All three should be 2xx. The search request is a read-only GET; do not POST.
If a canary fails, stop deploying, preserve the version IDs and logs, and report
the failure. Do not attempt further releases until the cause is understood.

## 8. Report and finish

Write `$RUN_DIR/summary.md` with:

- scrape status and link count;
- baseline and final gate results;
- dependency changes, including any update not completed and the exact blocker;
- commits and pushes;
- frontend Worker version and backend image/restart status;
- canary results;
- anything blocked or left for the user.

Attach or link the run folder in the final message. If blocked, send the email
below and report the concrete blocker; do not commit, push, or deploy.

## Blocker email

The notifier reads `~/repos/spyglass/.env.maintenance` (mode `600`, gitignored).
Send the alert before stopping on a genuine blocker:

```bash
cd "$HOME/repos/spyglass"
./scripts/notify-blocker.sh \
  "Spyglass maintenance blocked: <short reason>" \
  "Blocker: <what happened>
Run report: $RUN_DIR/summary.md
Last gate: $RUN_DIR/gate-final.log
No commit, push, or deploy was made." \
  || echo "WARNING: blocker email failed; record that in the report"
```

If the email fails, still record the blocker and mention the notification failure
in the report. Do not let a failed notification trigger a release.

## Genuine blockers

Stop and report, rather than guessing, when:

- credentials or SSH access are unavailable;
- production is unhealthy before any changes;
- an update requires an SDK/runtime/tool that cannot be installed or accessed;
- an update breaks the gate and repeated repair attempts make no progress;
- a release canary fails.
