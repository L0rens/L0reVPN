package io.lorevpn

import org.junit.Assert.*
import org.junit.Test

class ConnectionCommandsTest {
    @Test fun initialAndStoppedCommandsCannotRaiseTunnel() {
        val commands = ConnectionCommands()
        assertFalse(commands.allows(commands.ticket()))
        val connect = commands.start()
        assertTrue(commands.allows(connect))
        val stop = commands.stop()
        assertFalse(commands.allows(connect))
        assertFalse(commands.allows(stop))
        assertTrue(commands.matches(stop))
    }

    @Test fun rapidStopThenConnectNeverReauthorizesPreviousWork() {
        val commands = ConnectionCommands()
        val first = commands.start()
        val stop = commands.stop()
        val second = commands.start()
        assertFalse(commands.allows(first))
        assertFalse(commands.matches(stop))
        assertTrue(commands.allows(second))
    }

    @Test fun switchingInvalidatesOldHeartbeatAndRetry() {
        val commands = ConnectionCommands()
        val first = commands.start()
        val next = commands.start()
        assertFalse(commands.allows(first))
        assertTrue(commands.allows(next))
        commands.stop()
        assertFalse(commands.allows(next))
    }

    @Test fun repeatedEmergencyStopDoesNotAuthorizeAnyCommand() {
        val commands = ConnectionCommands()
        val connect = commands.start()
        repeat(10) { assertFalse(commands.allows(commands.stop())) }
        assertFalse(commands.allows(connect))
    }
}
