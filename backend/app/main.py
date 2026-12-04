from fastapi import FastAPI, HTTPException
import psycopg

app = FastAPI(title="VIP VPN Control Plane", root_path="/api")


@app.get("/healthz", include_in_schema=False)
def health():
    try:
        with psycopg.connect(connect_timeout=2) as db:
            db.execute("SELECT id FROM users LIMIT 1")
    except psycopg.Error as error:
        raise HTTPException(503, "database_unavailable") from error
    return {"status": "ok"}
