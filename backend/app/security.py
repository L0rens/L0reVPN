import hashlib
import os
import secrets
from datetime import datetime, timedelta, timezone
from typing import Annotated
from uuid import UUID

import jwt
from argon2 import PasswordHasher
from argon2.exceptions import VerificationError
from fastapi import Depends, HTTPException, Request
from fastapi.security import HTTPAuthorizationCredentials, HTTPBearer

from .db import connect

APP_ENV = os.environ.get("APP_ENV", "development")
SECRET = os.environ["APP_SECRET"]
if len(SECRET) < 32 or (APP_ENV != "development" and SECRET.startswith("dev-only")):
    raise RuntimeError("APP_SECRET requires a strong deployment-specific secret")

ISSUER = "vip-vpn"
ACCESS_SECONDS = 900
password_hasher = PasswordHasher(time_cost=3, memory_cost=32768, parallelism=2)
dummy_hash = password_hasher.hash(secrets.token_urlsafe(32))
bearer = HTTPBearer(auto_error=False)
ACCOUNT_COLUMNS = "id, email, role, status, created_at, updated_at, last_login_at"


def clock():
    return datetime.now(timezone.utc)


def digest(value: str):
    return hashlib.sha256(value.encode()).hexdigest()


def verify_password(password: str, password_hash: str | None):
    try:
        valid = password_hasher.verify(password_hash or dummy_hash, password)
    except VerificationError:
        return False
    return valid and password_hash is not None


def unauthorized():
    return HTTPException(401, "authentication_required", {"WWW-Authenticate": "Bearer"})


def session_tokens(user_id, session_id, refresh_token):
    now = clock()
    access = jwt.encode(
        {
            "sub": str(user_id), "sid": str(session_id), "iss": ISSUER,
            "aud": "vip-vpn-api", "iat": now,
            "exp": now + timedelta(seconds=ACCESS_SECONDS),
        },
        SECRET,
        algorithm="HS256",
    )
    return {
        "access_token": access, "refresh_token": refresh_token,
        "token_type": "bearer", "expires_in": ACCESS_SECONDS,
    }


def current_user(
    credentials: Annotated[HTTPAuthorizationCredentials | None, Depends(bearer)],
):
    if credentials is None or len(credentials.credentials) > 2048:
        raise unauthorized()
    try:
        claims = jwt.decode(
            credentials.credentials, SECRET, algorithms=["HS256"], issuer=ISSUER,
            audience="vip-vpn-api", options={"require": ["sub", "sid", "exp", "iat"]},
        )
        user_id, session_id = UUID(claims["sub"]), UUID(claims["sid"])
    except (jwt.PyJWTError, KeyError, ValueError, TypeError):
        raise unauthorized() from None
    with connect() as db:
        user = db.execute(
            f"""SELECT {', '.join('u.' + name for name in ACCOUNT_COLUMNS.split(', '))}
                FROM users u JOIN refresh_sessions s ON s.user_id = u.id
                WHERE u.id = %s AND s.id = %s AND u.status = 'active'
                  AND s.revoked_at IS NULL AND s.expires_at > now()""",
            (user_id, session_id),
        ).fetchone()
    if not user:
        raise unauthorized()
    return {**user, "session_id": session_id}


CurrentUser = Annotated[dict, Depends(current_user)]


def admin_user(user: CurrentUser):
    if user["role"] != "admin":
        raise HTTPException(403, "admin_required")
    return user


AdminUser = Annotated[dict, Depends(admin_user)]


def subscription(db, user_id):
    return db.execute(
        """SELECT id, starts_at, expires_at,
                  CASE
                      WHEN status <> 'active' THEN status
                      WHEN expires_at <= now() THEN 'expired'
                      WHEN starts_at > now() THEN 'pending'
                      ELSE 'active'
                  END AS status
           FROM subscriptions WHERE user_id = %s""",
        (user_id,),
    ).fetchone() or {"status": "pending", "id": None, "starts_at": None, "expires_at": None}


def require_vip(db, user_id):
    vip = subscription(db, user_id)
    if vip["status"] != "active":
        raise HTTPException(403, "vip_" + vip["status"])
    return vip


def client_address(request: Request):
    return request.headers.get("x-vpn-client-ip") or (
        request.client.host if request.client else "unknown"
    )


def rate_limit(action: str, identifier: str, limit: int):
    bucket = digest(f"{action}:{identifier}")
    with connect() as db:
        row = db.execute(
            """INSERT INTO rate_limits (bucket, started_at, hits)
               VALUES (%s, date_trunc('minute', now()), 1)
               ON CONFLICT (bucket, started_at)
               DO UPDATE SET hits = LEAST(rate_limits.hits + 1, %s)
               RETURNING hits""",
            (bucket, limit + 1),
        ).fetchone()
    if row["hits"] > limit:
        raise HTTPException(429, "rate_limit", {"Retry-After": "60"})
