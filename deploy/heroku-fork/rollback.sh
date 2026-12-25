#!/bin/sh
# Fork: put an earlier release back.   HEROKU_APP=<app name> sh deploy/heroku-fork/rollback.sh <version number>
set -e
: "${HEROKU_APP:?set HEROKU_APP to the name of the Heroku app}"; : "${1:?give the release version to go back to, for example 89}"
A="Authorization: Bearer ${HEROKU_API_KEY:-x}"; V='Accept: application/vnd.heroku+json; version=3'; api=https://api.heroku.com
id="$(curl -s "$api/apps/$HEROKU_APP/releases/${1#v}" -H "$A" -H "$V" | python3 -c 'import sys,json;print(json.load(sys.stdin)["id"])')"
curl -s -X POST "$api/apps/$HEROKU_APP/releases" -H "$A" -H "$V" -H 'Content-Type: application/json' -d "{\"release\":\"$id\"}" \
  | python3 -c 'import sys,json;r=json.load(sys.stdin);print("release v%s %s: %s" % (r["version"],r["status"],r["description"]))'
