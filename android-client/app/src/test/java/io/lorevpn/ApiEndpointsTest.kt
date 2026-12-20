package io.lorevpn

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.InetAddress

class ApiEndpointsTest {
    @Test fun parsesLiteralAddressesOnly() {
        val parsed = ApiEndpoints.parse("104.143.207.93, 2605:e440:17::20; 10.0.0.1 | example.com 192.168.1.1")
        assertEquals(listOf(InetAddress.getByName("104.143.207.93"), InetAddress.getByName("2605:e440:17::20")), parsed)
        assertTrue(ApiEndpoints.parse("").isEmpty())
    }
}
