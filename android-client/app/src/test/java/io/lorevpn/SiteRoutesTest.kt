package io.lorevpn

import java.net.InetAddress
import org.junit.Assert.*
import org.junit.Test

class SiteRoutesTest {
    private val all = "0.0.0.0/0, ::/0"
    @Test fun domainsOnly() {
        assertEquals("avito.ru", SiteRoutes.normalize("https://Avito.RU/item"))
        assertNull(SiteRoutes.normalize("192.0.2.1"))
        assertNull(SiteRoutes.normalize("https://host@site.example"))
        assertNull(SiteRoutes.normalize("localhost"))
    }
    @Test fun exactBypass() {
        assertEquals(all, SiteRoutes.allowed(all, emptySet()))
        val exceptions = setOf("192.0.2.1","192.0.2.2","2001:db8::4")
        val routes = SiteRoutes.allowed(all, exceptions.map { InetAddress.getByName(it) }.toSet()).split(", ")
        fun included(host: String): Boolean {
            val ip = InetAddress.getByName(host).address
            return routes.any {
                val net = InetAddress.getByName(it.substringBefore('/')).address
                net.size == ip.size && (0 until it.substringAfter('/').toInt()).all { i ->
                    ((net[i/8].toInt() xor ip[i/8].toInt()) and (128 shr (i%8))) == 0
                }
            }
        }
        exceptions.forEach { assertFalse(included(it)) }
        listOf("192.0.2.0","192.0.2.3","1.1.1.1","2001:db8::5","2001:db8::3").forEach { assertTrue(included(it)) }
    }
}
