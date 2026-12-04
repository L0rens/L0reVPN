FROM python:3.12-slim-bookworm
WORKDIR /app
COPY --chown=10001:10001 server.py .
USER 10001:10001
CMD ["python", "server.py"]
