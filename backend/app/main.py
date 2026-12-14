import asyncio
import os
from contextlib import asynccontextmanager, suppress

import psycopg
from fastapi import FastAPI, HTTPException, Request
from fastapi.exceptions import RequestValidationError
from fastapi.middleware.cors import CORSMiddleware
from fastapi.responses import JSONResponse

from .admin import router as admin_router
from .auth import router as auth_router
from .db import connect
from .legal import router as legal_router
from .maintenance import maintain
from .reports import router as reports_router
from .updates import enabled as mirror_enabled, mirror_updates, router as updates_router
from .vpn import router as vpn_router

@asynccontextmanager
async def lifespan(_app):
    tasks = []
    if os.getenv("VPN_MAINTENANCE") == "1":
        tasks.append(asyncio.create_task(maintain()))
        if mirror_enabled():
            tasks.append(asyncio.create_task(mirror_updates()))
    try:
        yield
    finally:
        for task in tasks:
            task.cancel()
            with suppress(asyncio.CancelledError):
                await task


app = FastAPI(title="VIP VPN Control Plane", root_path="/api", lifespan=lifespan)
app.add_middleware(
    CORSMiddleware,
    allow_origins=[os.environ["APP_ORIGIN"]],
    allow_methods=["GET", "POST", "PATCH", "DELETE"],
    allow_headers=["Authorization", "Content-Type", "X-Client-Session"],
)
app.include_router(auth_router)
app.include_router(vpn_router)
app.include_router(admin_router)
app.include_router(legal_router)
app.include_router(reports_router)
app.include_router(updates_router)


@app.exception_handler(RequestValidationError)
async def validation_error(_request: Request, _error: RequestValidationError):
    return JSONResponse({"detail": "invalid_input"}, status_code=422)


@app.get("/healthz", include_in_schema=False)
def health():
    try:
        with connect() as db:
            db.execute("SELECT id FROM users LIMIT 1")
    except psycopg.Error as error:
        raise HTTPException(503, "database_unavailable") from error
    return {"status": "ok"}
