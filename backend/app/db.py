import psycopg
from psycopg.rows import dict_row


def connect():
    return psycopg.connect(connect_timeout=3, row_factory=dict_row)
