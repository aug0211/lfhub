#!/bin/sh
# Heroku gives the port in PORT and the database in DATABASE_URL
# (postgres://user:password@host:port/database). Heroku can rotate the
# password, so the connection string is built from it at every start.
set -e
: "${PORT:?PORT is not set}"
: "${DATABASE_URL:?DATABASE_URL is not set}"
url="${DATABASE_URL#*://}"
userinfo="${url%%@*}"
rest="${url#*@}"
user="${userinfo%%:*}"
password="${userinfo#*:}"
hostport="${rest%%/*}"
database="${rest#*/}"
database="${database%%\?*}"
host="${hostport%%:*}"
port="${hostport##*:}"
[ "$port" = "$hostport" ] && port=5432
# Essential-0 allows 20 connections; the hub needs far fewer.
export DatabaseConnectionstring="Host=$host;Port=$port;Username=$user;Password=$password;Database=$database;SSL Mode=Require;Maximum Pool Size=10"
export ASPNETCORE_HTTP_PORTS="$PORT"
unset ASPNETCORE_URLS
exec /app/lfhub
