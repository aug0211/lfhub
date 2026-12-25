# Fork: LF Hub on Heroku. This fork's image, started by a script that maps Heroku's
# PORT and DATABASE_URL to the settings the hub reads. The tag is the commit the
# image was built from; release.sh fills it in for the commit being released.
FROM ghcr.io/aug0211/lfhub:__COMMIT__
COPY start.sh /app/start.sh
ENTRYPOINT []
CMD ["/bin/sh", "/app/start.sh"]
