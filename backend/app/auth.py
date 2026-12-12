import secrets
from typing import Annotated

from fastapi import APIRouter, Request, Response
from pydantic import AliasChoices, BaseModel, ConfigDict, Field, field_validator

from .db import connect
from .security import (
    CurrentUser, client_address, digest, rate_limit, session_tokens, subscription,
    unauthorized, verify_password,
)

router = APIRouter()
NewLogin = Annotated[str, Field(pattern=r"^[a-zA-Z0-9][a-zA-Z0-9._-]{2,63}$")]
NewPassword = Annotated[str, Field(min_length=12, max_length=128)]
OpaqueToken = Annotated[str, Field(min_length=32, max_length=128)]


class Input(BaseModel):
    model_config = ConfigDict(extra="forbid")


class Login(Input):
    login: Annotated[str, Field(validation_alias=AliasChoices("login", "email"), max_length=254)]
    password: Annotated[str, Field(min_length=1, max_length=128)]

    @field_validator("login")
    @classmethod
    def normalize_login(cls, value):
        value = value.strip().casefold()
        if not value or any(char.isspace() or not char.isprintable() for char in value):
            raise ValueError("invalid_login")
        return value


class Refresh(Input):
    refresh_token: OpaqueToken


@router.post("/auth/login")
def login(data: Login, request: Request, response: Response):
    rate_limit("login", client_address(request), 30)
    rate_limit("login-account", data.login, 8)
    with connect() as db:
        user = db.execute(
            "SELECT id, status, password_hash FROM users WHERE login = %s",
            (data.login,),
        ).fetchone()
        valid = verify_password(data.password, user["password_hash"] if user else None)
        if not valid or user["status"] != "active":
            raise unauthorized()
        locked = db.execute(
            """UPDATE users SET last_login_at = now()
               WHERE id = %s AND status = 'active' AND password_hash = %s
               RETURNING id""",
            (user["id"], user["password_hash"]),
        ).fetchone()
        if not locked:
            raise unauthorized()
        token = secrets.token_urlsafe(48)
        session = db.execute(
            """INSERT INTO refresh_sessions (user_id, token_hash, expires_at)
               VALUES (%s, %s, now() + interval '30 days') RETURNING id""",
            (user["id"], digest(token)),
        ).fetchone()
        vip = subscription(db, user["id"])
    response.headers["Cache-Control"] = "no-store"
    return {**session_tokens(user["id"], session["id"], token), "subscription": vip}


@router.post("/auth/refresh")
def refresh(data: Refresh, request: Request, response: Response):
    rate_limit("refresh", client_address(request), 90)
    token = secrets.token_urlsafe(48)
    with connect() as db:
        session = db.execute(
            """UPDATE refresh_sessions s SET token_hash = %s FROM users u
               WHERE s.token_hash = %s AND s.user_id = u.id AND u.status = 'active'
                 AND s.revoked_at IS NULL AND s.expires_at > now()
               RETURNING s.id, s.user_id""",
            (digest(token), digest(data.refresh_token)),
        ).fetchone()
        if not session:
            raise unauthorized()
    response.headers["Cache-Control"] = "no-store"
    return session_tokens(session["user_id"], session["id"], token)


@router.post("/auth/logout", status_code=204)
def logout(user: CurrentUser):
    with connect() as db:
        db.execute("UPDATE refresh_sessions SET revoked_at = now() WHERE id = %s", (user["session_id"],))


@router.get("/me")
def me(user: CurrentUser):
    # Older client builds still read the identifier from the email field.
    return {**{key: value for key, value in user.items() if key != "session_id"}, "email": user["login"]}


@router.get("/me/subscription")
def me_subscription(user: CurrentUser):
    with connect() as db:
        return subscription(db, user["id"])
