"""Initial control-plane schema."""
from alembic import op

revision = "0001"
down_revision = None


def upgrade():
    op.execute("""
        CREATE TABLE users (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            email text NOT NULL UNIQUE,
            password_hash text NOT NULL,
            role text NOT NULL DEFAULT 'vip_user' CHECK (role IN ('admin','vip_user')),
            status text NOT NULL DEFAULT 'active' CHECK (status IN ('active','blocked','deleted')),
            created_at timestamptz NOT NULL DEFAULT now(),
            updated_at timestamptz NOT NULL DEFAULT now(),
            last_login_at timestamptz
        );
        CREATE TABLE subscriptions (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            user_id uuid NOT NULL UNIQUE REFERENCES users,
            status text NOT NULL CHECK (status IN ('active','expired','suspended','cancelled','pending')),
            starts_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL CHECK (expires_at > starts_at),
            created_by uuid REFERENCES users,
            created_at timestamptz NOT NULL DEFAULT now(),
            updated_at timestamptz NOT NULL DEFAULT now()
        );
        CREATE TABLE vpn_servers (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            name text NOT NULL,
            country text NOT NULL,
            city text NOT NULL,
            hostname text NOT NULL,
            current_ip inet,
            wireguard_port integer NOT NULL CHECK (wireguard_port BETWEEN 1 AND 65535),
            public_key text NOT NULL UNIQUE,
            pool_index integer GENERATED ALWAYS AS IDENTITY UNIQUE CHECK (pool_index BETWEEN 1 AND 255),
            status text NOT NULL DEFAULT 'offline' CHECK (status IN ('online','offline','maintenance','disabled')),
            load_percent integer CHECK (load_percent BETWEEN 0 AND 100),
            ping_ms integer CHECK (ping_ms >= 0),
            is_active boolean NOT NULL DEFAULT true,
            last_health_check_at timestamptz,
            deleted_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT now(),
            updated_at timestamptz NOT NULL DEFAULT now()
        );
        CREATE TABLE devices (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            user_id uuid NOT NULL REFERENCES users,
            device_name text NOT NULL,
            platform text NOT NULL CHECK (platform IN ('android','windows','linux')),
            platform_version text,
            app_version text,
            public_key text NOT NULL UNIQUE,
            peer_identifier uuid NOT NULL DEFAULT gen_random_uuid() UNIQUE,
            last_ip inet,
            last_seen_at timestamptz NOT NULL DEFAULT now(),
            revoked_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT now(),
            updated_at timestamptz NOT NULL DEFAULT now()
        );
        CREATE TABLE server_peers (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            device_id uuid NOT NULL REFERENCES devices,
            server_id uuid NOT NULL REFERENCES vpn_servers,
            public_key text NOT NULL,
            allowed_ip inet NOT NULL,
            allowed_ipv6 inet NOT NULL,
            peer_identifier uuid NOT NULL DEFAULT gen_random_uuid() UNIQUE,
            status text NOT NULL CHECK (status IN ('active','revoked')),
            lease_expires_at timestamptz NOT NULL,
            last_handshake_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT now(),
            revoked_at timestamptz,
            UNIQUE (server_id, allowed_ip),
            UNIQUE (server_id, allowed_ipv6)
        );
        CREATE UNIQUE INDEX active_peer_device_idx ON server_peers (device_id) WHERE status = 'active';
        CREATE INDEX peers_expiry_idx ON server_peers (lease_expires_at) WHERE status = 'active';
        CREATE INDEX devices_user_idx ON devices (user_id);
        CREATE TABLE connection_events (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            user_id uuid NOT NULL REFERENCES users,
            device_id uuid REFERENCES devices,
            server_id uuid REFERENCES vpn_servers,
            event_type text NOT NULL,
            error_code text,
            created_at timestamptz NOT NULL DEFAULT now()
        );
        CREATE TABLE admin_audit_logs (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            admin_user_id uuid NOT NULL REFERENCES users,
            action text NOT NULL,
            target_type text NOT NULL,
            target_id uuid,
            metadata jsonb NOT NULL DEFAULT '{}',
            created_at timestamptz NOT NULL DEFAULT now()
        );
        CREATE TABLE refresh_sessions (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            user_id uuid NOT NULL REFERENCES users,
            token_hash text NOT NULL UNIQUE,
            expires_at timestamptz NOT NULL,
            revoked_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT now()
        );
        CREATE INDEX refresh_user_idx ON refresh_sessions (user_id);
        CREATE TABLE one_time_tokens (
            token_hash text PRIMARY KEY,
            user_id uuid NOT NULL REFERENCES users,
            purpose text NOT NULL,
            device_id uuid REFERENCES devices,
            peer_id uuid REFERENCES server_peers,
            expires_at timestamptz NOT NULL
        );
        CREATE TABLE rate_limits (
            bucket text NOT NULL,
            started_at timestamptz NOT NULL,
            hits integer NOT NULL,
            PRIMARY KEY (bucket, started_at)
        )
    """)


def downgrade():
    op.execute("""
        DROP TABLE rate_limits, one_time_tokens, refresh_sessions, admin_audit_logs,
            connection_events, server_peers, devices, vpn_servers, subscriptions, users
    """)
