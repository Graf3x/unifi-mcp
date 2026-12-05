#!/usr/bin/env bash
# Mails the owner when the scheduled smoke check fails. deploy/systemd/unifi-mcp-smoke-alert.service runs it, started by
# the check's unit through OnFailure=, with the check's unit name as its argument.
#
#   SMOKE_ALERT_TO=you@example.com tools/smoke-alert.sh <unit>
#
# The mail holds the check's last 40 log lines from the journal: one pass or fail line per check, nothing secret. While
# the check keeps failing it mails at most once every SMOKE_ALERT_EVERY seconds (6 hours by default); a run that passed
# since the last mail makes the next failure a new one, mailed at once. It remembers the last mail in
# $STATE_DIRECTORY/last-alert (systemd's StateDirectory=). Needs a working `mail` command (bsd-mailx or mailutils, with
# a mail transfer agent such as msmtp-mta set up to relay) and journalctl.
set -euo pipefail

unit=${1:?usage: SMOKE_ALERT_TO=<address> tools/smoke-alert.sh <unit>}
to=${SMOKE_ALERT_TO:-}
if [ -z "$to" ]; then
  echo "smoke-alert: set SMOKE_ALERT_TO (in /etc/unifi-mcp/smoke-alert.env) to the address that gets the mail" >&2
  exit 2
fi
every=${SMOKE_ALERT_EVERY:-21600}
state=${STATE_DIRECTORY:-/var/lib/unifi-mcp-smoke}
stamp="$state/last-alert"
now=$(date +%s)

if [ -s "$stamp" ]; then
  last=$(tr -dc '0-9' < "$stamp")
  if [ -n "$last" ] && [ $((now - last)) -lt "$every" ]; then
    # Still the same failure, unless the check passed in between. The log is read to its end first: grep -q in a pipe
    # stops at the first match, journalctl then dies of SIGPIPE, and under pipefail that reads as "has not passed".
    since=$(journalctl -u "$unit" --since "@$last" -o cat --no-pager 2>/dev/null || true)
    if ! grep -q '^smoke: passed$' <<<"$since"; then
      echo "smoke-alert: mailed $(( (now - last) / 60 )) minutes ago and the check has not passed since; not mailing again"
      exit 0
    fi
  fi
fi

host=${HOSTNAME:-$(uname -n)}
{
  echo "The unifi-mcp smoke check ($unit) failed on $host at $(date -u '+%Y-%m-%d %H:%M UTC')."
  echo "Its last lines:"
  echo
  journalctl -u "$unit" -n 40 -o cat --no-pager 2>&1 || echo "(journalctl could not read the unit's log)"
  echo
  echo "Run it again by hand: sudo systemctl start $unit, then journalctl -u $unit -n 20."
  echo "No more mail for this failure for $((every / 3600)) hours, unless the check passes in between."
} | mail -s "unifi-mcp smoke check failed on $host" "$to"
mkdir -p "$state"
echo "$now" > "$stamp"
echo "smoke-alert: mailed $to"
