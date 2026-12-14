"""Problem reports: the apps send diagnostics, the Telegram bot delivers them to the administrators."""
from typing import Annotated, Literal
from uuid import UUID

from fastapi import APIRouter, HTTPException, Query
from pydantic import Field

from .auth import Input
from .db import connect
from .security import AdminUser, CurrentUser, rate_limit

router = APIRouter()
DAILY_LIMIT = 20
REPORT_FIELDS = """r.id, r.platform, r.app_version, r.comment, r.details, r.created_at, r.delivered_at,
    u.login AS login"""
Printable = r"^[^\x00]*$"


class Report(Input):
    platform: Literal["android", "windows", "linux"]
    app_version: Annotated[str | None, Field(max_length=40, pattern=r"^[0-9A-Za-z.+_-]*$")] = None
    comment: Annotated[str | None, Field(max_length=1000, pattern=Printable)] = None
    details: Annotated[str, Field(min_length=1, max_length=16000, pattern=Printable)]


@router.post("/reports", status_code=201)
def send_report(data: Report, user: CurrentUser):
    rate_limit("report", str(user["id"]), 2)
    with connect() as db:
        sent = db.execute(
            "SELECT count(*) AS n FROM client_reports WHERE user_id = %s AND created_at > now() - interval '1 day'",
            (user["id"],),
        ).fetchone()["n"]
        if sent >= DAILY_LIMIT:
            raise HTTPException(429, "rate_limit", {"Retry-After": "3600"})
        row = db.execute(
            """INSERT INTO client_reports (user_id, platform, app_version, comment, details)
               VALUES (%s, %s, %s, %s, %s) RETURNING id, created_at""",
            (user["id"], data.platform, data.app_version, (data.comment or "").strip() or None, data.details),
        ).fetchone()
    return row


@router.get("/admin/reports")
def list_reports(_admin: AdminUser, pending: bool = False,
                 limit: Annotated[int, Query(ge=1, le=50)] = 10):
    with connect() as db:
        return db.execute(
            f"""SELECT {REPORT_FIELDS} FROM client_reports r JOIN users u ON u.id = r.user_id
                WHERE NOT %s OR r.delivered_at IS NULL ORDER BY r.created_at {'ASC' if pending else 'DESC'} LIMIT %s""",
            (pending, limit),
        ).fetchall()


@router.post("/admin/reports/{report_id}/delivered", status_code=204)
def mark_delivered(report_id: UUID, _admin: AdminUser):
    with connect() as db:
        row = db.execute(
            "UPDATE client_reports SET delivered_at = COALESCE(delivered_at, now()) WHERE id = %s RETURNING id",
            (report_id,),
        ).fetchone()
    if not row:
        raise HTTPException(404, "report_not_found")
