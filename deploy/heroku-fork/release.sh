#!/bin/sh
# Fork: release one hub commit to the Heroku app, then check that it runs.
#   HEROKU_APP=<app name> sh deploy/heroku-fork/release.sh [commit]
# The commit defaults to origin/dev. The app's name and address are never printed and
# never stored in the repository. HEROKU_API_KEY is used when set; a session whose
# network adds the Heroku credential by itself can leave it unset.
set -e
: "${HEROKU_APP:?set HEROKU_APP to the name of the Heroku app}"
here="$(cd "$(dirname "$0")" && pwd)"; repo="${LFHUB_REPO:-aug0211/lfhub}"
commit="$(git -C "$here" rev-parse "${1:-origin/dev}")"; short="$(printf %.7s "$commit")"
A="Authorization: Bearer ${HEROKU_API_KEY:-x}"; V='Accept: application/vnd.heroku+json; version=3'; api=https://api.heroku.com
json() { python3 -c "import sys,json;d=json.load(sys.stdin);print($1)"; }

# 1. The image for this commit has to exist: CI's build-and-push job must be green.
if command -v gh >/dev/null 2>&1; then
  ci="$(gh api "repos/$repo/commits/$commit/check-runs" --jq '[.check_runs[]|select(.name=="build-and-push")|.conclusion]|first' 2>/dev/null || true)"
  [ "$ci" = success ] || { echo "no image for $short yet (build-and-push: ${ci:-not found})"; exit 1; }
else
  echo "gh not found: not checking CI for $short"
fi

# 2. The package: the Dockerfile pinned to that image, heroku.yml and start.sh.
tmp="$(mktemp -d)"; trap 'rm -rf "$tmp"' EXIT
sed "s|__COMMIT__|$commit|" "$here/Dockerfile" > "$tmp/Dockerfile"; cp "$here/heroku.yml" "$here/start.sh" "$tmp/"
tar czf "$tmp/source.tgz" -C "$tmp" Dockerfile heroku.yml start.sh

# 3. Upload it and start the build.
before="$(curl -s "$api/apps/$HEROKU_APP/releases" -H "$A" -H "$V" -H 'Range: version ..; order=desc, max=1' | json 'd[0]["version"]')"
src="$(curl -s -X POST "$api/sources" -H "$A" -H "$V")"
put="$(printf '%s' "$src" | json 'd["source_blob"]["put_url"]')"; get="$(printf '%s' "$src" | json 'd["source_blob"]["get_url"]')"
curl -s -X PUT "$put" -H 'Content-Type:' --data-binary @"$tmp/source.tgz" >/dev/null
id="$(curl -s -X POST "$api/apps/$HEROKU_APP/builds" -H "$A" -H "$V" -H 'Content-Type: application/json' \
  -d "{\"source_blob\":{\"url\":\"$get\",\"version\":\"$short\"}}" | json 'd["id"]')"
st=pending; i=0
while [ "$st" = pending ] && [ "$i" -lt 60 ]; do
  sleep 10; i=$((i+1)); st="$(curl -s "$api/apps/$HEROKU_APP/builds/$id" -H "$A" -H "$V" | json 'd["status"]')"
done
echo "build $short: $st"; [ "$st" = succeeded ] || exit 1

# 4. Checks: a new release, both health endpoints answer 200, the web dyno is up on it.
sleep 25; bad=0
now="$(curl -s "$api/apps/$HEROKU_APP/releases" -H "$A" -H "$V" -H 'Range: version ..; order=desc, max=1' | json 'd[0]["version"]')"
[ "$now" != "$before" ] || { echo "no new release (still v$before)"; bad=1; }
url="$(curl -s "$api/apps/$HEROKU_APP" -H "$A" -H "$V" | json 'd["web_url"].rstrip("/")')"
for p in healthz livez; do
  code="$(curl -s -o /dev/null -m 20 -w '%{http_code}' "$url/$p")"; echo "$p $code"; [ "$code" = 200 ] || bad=1
done
curl -s "$api/apps/$HEROKU_APP/dynos" -H "$A" -H "$V" | python3 -c 'import sys,json
for d in json.load(sys.stdin): print(d["type"],d["state"],"release",d["release"]["version"])'
up="$(curl -s "$api/apps/$HEROKU_APP/dynos" -H "$A" -H "$V" | json "sum(1 for x in d if x['type']=='web' and x['state']=='up' and x['release']['version']==$now)")"
[ "$up" -ge 1 ] || { echo "no web dyno up on v$now"; bad=1; }
if [ "$bad" = 0 ]; then echo "release v$now is live (was v$before)"; else echo "release v$now FAILED its checks; roll back with: sh deploy/heroku-fork/rollback.sh $before"; exit 1; fi
