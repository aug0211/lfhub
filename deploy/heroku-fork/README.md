# Releasing this fork's hub to Heroku

Fork-only. Upstream does not use any of this.

A release is a small Heroku build: a Dockerfile that starts from the image CI pushed for one
commit, plus `start.sh`, which turns Heroku's `PORT` and `DATABASE_URL` into the settings the
hub reads. The hub itself is never built on Heroku.

## What is here

| File | Purpose |
|---|---|
| `Dockerfile` | `FROM` the commit's image on ghcr.io; `release.sh` fills in the commit |
| `heroku.yml` | Tells Heroku to build the web process from the Dockerfile |
| `start.sh` | Runs in the dyno: builds the database connection string at every start |
| `release.sh` | Packages, uploads, builds, then checks the release |
| `rollback.sh` | Puts an earlier release back |

## What you need

- Heroku API access for the app: `HEROKU_API_KEY`, or a session whose network adds the
  credential for api.heroku.com by itself.
- `HEROKU_APP`: the app's name. It is passed in the environment and must stay out of this
  repository, as must the app's address.
- `gh`, signed in, so the script can see whether CI built the image. Without it the script
  says so and goes on.

## Steps

1. Push the commit to `dev` and wait for CI: `test` and `build-and-push` both green.
2. Run `HEROKU_APP=<app name> sh deploy/heroku-fork/release.sh` (add a commit to release
   something other than `origin/dev`).
3. Read the output. A good release ends with `release vN is live`.

## What the script checks before it calls a release good

- CI's `build-and-push` job succeeded for the commit, so the image exists.
- The Heroku build succeeded and a new release number appeared.
- `/healthz` and `/livez` both answer 200.
- A web dyno is up on the new release.

If any check fails the script exits with an error and prints the rollback command.

## Rolling back

`HEROKU_APP=<app name> sh deploy/heroku-fork/rollback.sh <version>` creates a new release
with the earlier release's build. The version is the number Heroku shows, for example 89.

## When no release is needed

A commit that changes only tests or documents produces the same hub. Releasing it only
restarts the dyno, so leave the running release in place.

## Secrets

None are stored here. Config vars, the database URL, the APNs key and every token stay in
Heroku. `start.sh` reads them from the environment at start and prints nothing.
