package io.lorevpn

import java.util.concurrent.atomic.AtomicLong

/** Odd tickets authorize a tunnel; even tickets cancel it. A new command invalidates all older work. */
internal class ConnectionCommands {
    private val current = AtomicLong(0)
    fun start(): Long = current.updateAndGet { if (it and 1L == 0L) it + 1 else it + 2 }
    fun stop(): Long = current.updateAndGet { if (it and 1L == 0L) it + 2 else it + 1 }
    fun ticket(): Long = current.get()
    fun matches(ticket: Long): Boolean = current.get() == ticket
    fun allows(ticket: Long): Boolean = ticket and 1L == 1L && matches(ticket)
}
