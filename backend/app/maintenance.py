import asyncio
import logging
from concurrent.futures import ThreadPoolExecutor

from .db import connect
from .peers import revoke, sync_server

logger = logging.getLogger(__name__)


def maintenance_tick():
    with connect() as db:
        affected = revoke(
            db, """p.lease_expires_at <= now() OR d.revoked_at IS NOT NULL OR NOT EXISTS (
                     SELECT 1 FROM users u JOIN subscriptions s ON s.user_id = u.id
                     WHERE u.id = d.user_id AND u.status = 'active' AND s.status = 'active'
                     AND s.starts_at <= now() AND s.expires_at > now())""", (),
        )
        servers = {
            row["id"] for row in db.execute(
                """SELECT id FROM vpn_servers WHERE deleted_at IS NULL
                   AND (is_active OR updated_at > now() - interval '3 minutes')"""
            )
        } | affected
        db.execute("DELETE FROM one_time_tokens WHERE expires_at <= now()")
        db.execute("DELETE FROM rate_limits WHERE started_at < now() - interval '1 day'")
        db.execute("DELETE FROM refresh_sessions WHERE expires_at <= now() - interval '1 day'")
    with ThreadPoolExecutor(max_workers=8) as pool:
        list(pool.map(sync_server, servers))


async def maintain():
    while True:
        try:
            await asyncio.to_thread(maintenance_tick)
        except Exception:
            logger.error("VPN maintenance tick failed")
        await asyncio.sleep(15)
