package io.lorevpn

import org.junit.Assert.*
import org.junit.Test
import java.time.Instant

class ContractTest {
    @Test fun requiresHttpsAndNormalizesApiRoot() {
        assertNull(apiOrigin("http://api.vpn.test"))
        assertNull(apiOrigin("https://user@api.vpn.test"))
        assertNull(apiOrigin("https://api.vpn.test/api?token=sample"))
        assertEquals("https://api.vpn.test/api/", apiOrigin("https://api.vpn.test")!!.toString())
    }

    @Test fun retryBackOffGrowsAndIsCapped() {
        assertEquals(10L, retryDelaySeconds(1))
        assertEquals(20L, retryDelaySeconds(2))
        assertEquals(80L, retryDelaySeconds(4))
        assertEquals(120L, retryDelaySeconds(9))
    }

    @Test fun vipStateFollowsStatus() {
        assertEquals(Stage.Disconnected, accessStage("active"))
        assertEquals(Stage.SubscriptionExpired, accessStage("expired"))
        assertEquals(Stage.SubscriptionExpired, accessStage("pending"))
    }

    @Test fun endpointOrKeyChangeRequiresReconnect() {
        val lease = Lease("server", "device", "lt.vpn.test:51820", "old", Instant.now(), "", "", "", 25)
        assertFalse(heartbeatRequiresReconnect(lease, lease.endpoint, lease.serverKey))
        assertTrue(heartbeatRequiresReconnect(lease, "updated.vpn.test:51820", lease.serverKey))
        assertTrue(heartbeatRequiresReconnect(lease, lease.endpoint, "new"))
        assertEquals(3, MAX_ATTEMPTS)
    }

    @Test fun onlyCanonicalManagedEndpointsBypassDns() {
        assertEquals("13.140.197.161:51820", tunnelEndpoint("13-140-197-161.sslip.io:51820"))
        assertEquals("vpn.example.com:51820", tunnelEndpoint("vpn.example.com:51820"))
        assertEquals("[2001:db8::1]:51820", tunnelEndpoint("[2001:db8::1]:51820"))
        assertEquals("013-140-197-161.sslip.io:51820", tunnelEndpoint("013-140-197-161.sslip.io:51820"))
        assertEquals("13-140-197-256.sslip.io:51820", tunnelEndpoint("13-140-197-256.sslip.io:51820"))
    }
}
