import logging
import os
import secrets
import smtplib
import ssl
from datetime import timedelta
from email.message import EmailMessage
from typing import Annotated

from email_validator import EmailNotValidError, validate_email
from fastapi import APIRouter, BackgroundTasks, HTTPException, Request, Response
from psycopg.errors import UniqueViolation
from pydantic import BaseModel, ConfigDict, Field, field_validator

from .db import connect
from .security import (
    ACCOUNT_COLUMNS, APP_ENV, CurrentUser, client_address, digest, password_hasher,
    rate_limit, session_tokens, subscription, unauthorized, verify_password,
)

router = APIRouter()
logger = logging.getLogger(__name__)
NewPassword = Annotated[str, Field(min_length=12, max_length=128)]
OpaqueToken = Annotated[str, Field(min_length=32, max_length=128)]


class Input(BaseModel):
    model_config = ConfigDict(extra="forbid")


class EmailInput(Input):
    email: Annotated[str, Field(max_length=254)]

    @field_validator("email")
    @classmethod
    def normalize_email(cls, value):
        try:
            return validate_email(
                value.strip(), check_deliverability=False, test_environment=APP_ENV == "development",
            ).normalized.casefold()
        except EmailNotValidError:
            raise ValueError("invalid_email") from None


class Register(EmailInput):
    password: NewPassword


class Login(EmailInput):
    password: Annotated[str, Field(min_length=1, max_length=128)]


class Profile(Login):
    pass


class Refresh(Input):
    refresh_token: OpaqueToken


class Reset(Input):
    reset_token: OpaqueToken
    password: NewPassword


def send_reset(email: str, token: str):
    message = EmailMessage()
    message["From"] = os.environ["SMTP_FROM"]
    message["To"] = email
    message["Subject"] = "VIP VPN password reset"
    message.set_content(f"Enter this one-time code in the app within 20 minutes:\n\n{token}\n")
    try:
        with smtplib.SMTP(os.environ["SMTP_HOST"], int(os.getenv("SMTP_PORT", "587")), timeout=10) as smtp:
            smtp.starttls(context=ssl.create_default_context())
            if os.getenv("SMTP_USERNAME"):
                smtp.login(os.environ["SMTP_USERNAME"], os.environ["SMTP_PASSWORD"])
            smtp.send_message(message)
    except (OSError, ValueError, KeyError, smtplib.SMTPException):
        logger.warning("Password reset delivery failed")


@router.post("/auth/register", status_code=201)
def register(data: Register, request: Request):
    rate_limit("register", client_address(request), 6)
    password_hash = password_hasher.hash(data.password)
    try:
        with connect() as db:
            user = db.execute(
                f"INSERT INTO users (email, password_hash) VALUES (%s, %s) RETURNING {ACCOUNT_COLUMNS}",
                (data.email, password_hash),
            ).fetchone()
    except UniqueViolation:
        raise HTTPException(409, "email_in_use") from None
    return user


@router.post("/auth/login")
def login(data: Login, request: Request, response: Response):
    rate_limit("login", client_address(request), 30)
    rate_limit("login-account", data.email, 8)
    with connect() as db:
        user = db.execute(
            "SELECT id, status, password_hash FROM users WHERE email = %s",
            (data.email,),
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


@router.post("/auth/forgot-password", status_code=202)
def forgot_password(data: EmailInput, request: Request, tasks: BackgroundTasks):
    rate_limit("reset", client_address(request), 10)
    rate_limit("reset-account", data.email, 3)
    if not os.getenv("SMTP_HOST"):
        return {"status": "accepted"}
    with connect() as db:
        user = db.execute(
            "SELECT id FROM users WHERE email = %s AND status = 'active' FOR UPDATE",
            (data.email,),
        ).fetchone()
        if user:
            token = secrets.token_urlsafe(48)
            db.execute("DELETE FROM one_time_tokens WHERE user_id = %s AND purpose = 'reset'", (user["id"],))
            db.execute(
                """INSERT INTO one_time_tokens (token_hash, user_id, purpose, expires_at)
                   VALUES (%s, %s, 'reset', now() + interval '20 minutes')""",
                (digest(token), user["id"]),
            )
            tasks.add_task(send_reset, data.email, token)
    return {"status": "accepted"}


@router.post("/auth/reset-password", status_code=204)
def reset_password(data: Reset, request: Request):
    rate_limit("reset-submit", client_address(request), 10)
    with connect() as db:
        row = db.execute(
            """SELECT t.user_id FROM one_time_tokens t JOIN users u ON u.id = t.user_id
               WHERE t.token_hash = %s AND t.purpose = 'reset' AND t.expires_at > now()
                 AND u.status = 'active' FOR UPDATE OF u""",
            (digest(data.reset_token),),
        ).fetchone()
        if not row:
            raise HTTPException(400, "invalid_reset_token")
        consumed = db.execute(
            "DELETE FROM one_time_tokens WHERE token_hash = %s RETURNING user_id",
            (digest(data.reset_token),),
        ).fetchone()
        if not consumed:
            raise HTTPException(400, "invalid_reset_token")
        db.execute(
            "UPDATE users SET password_hash = %s, updated_at = now() WHERE id = %s",
            (password_hasher.hash(data.password), row["user_id"]),
        )
        db.execute("UPDATE refresh_sessions SET revoked_at = now() WHERE user_id = %s", (row["user_id"],))


@router.get("/me")
def me(user: CurrentUser):
    return {key: value for key, value in user.items() if key != "session_id"}


@router.patch("/me")
def update_me(data: Profile, user: CurrentUser, request: Request):
    rate_limit("update-me", str(user["id"]), 5)
    try:
        with connect() as db:
            current = db.execute(
                "SELECT password_hash FROM users WHERE id = %s AND status = 'active' FOR UPDATE",
                (user["id"],),
            ).fetchone()
            if not current or not verify_password(data.password, current["password_hash"]):
                raise unauthorized()
            result = db.execute(
                f"UPDATE users SET email = %s, updated_at = now() WHERE id = %s RETURNING {ACCOUNT_COLUMNS}",
                (data.email, user["id"]),
            ).fetchone()
            db.execute("DELETE FROM one_time_tokens WHERE user_id = %s AND purpose = 'reset'", (user["id"],))
            return result
    except UniqueViolation:
        raise HTTPException(409, "email_in_use") from None


@router.get("/me/subscription")
def me_subscription(user: CurrentUser):
    with connect() as db:
        return subscription(db, user["id"])
