package io.lorevpn

import java.net.Inet4Address
import java.net.Inet6Address
import java.net.InetAddress

/**
 * Addresses of the API server that the app may connect to directly, next to what DNS says.
 * A stale DNS record must not take the service down. TLS is still checked against the API hostname,
 * so an address only decides where the connection goes, never whom the app trusts.
 *
 * Known addresses come from the build (deploy/api-endpoints.txt). A new server address reaches the app
 * with a new build; until then the VPN nodes relay the API (vpn-server/api-relay.sh).
 */
internal object ApiEndpoints {
    private const val MAX_ADDRESSES = 8
    private val ipv4 = Regex("""\A(?:\d{1,3}\.){3}\d{1,3}\z""")
    private val ipv6 = Regex("""\A[0-9a-fA-F:]{2,39}\z""")

    val built: List<InetAddress> by lazy { parse(BuildConfig.API_ADDRESSES) }

    /** Every known address. */
    fun all(): List<InetAddress> = built

    /** Parses "1.2.3.4, 2001:db8::1" (also ; | or spaces) without any DNS lookup. Private addresses are skipped. */
    fun parse(value: String?): List<InetAddress> = value.orEmpty()
        .split(',', ';', '|', ' ', '\n', '\r', '\t')
        .map { it.trim() }
        .filter { it.isNotEmpty() && (ipv4.matches(it) || ':' in it && ipv6.matches(it)) }
        .mapNotNull { runCatching { InetAddress.getByName(it) }.getOrNull() }
        .filter(::isPublic)
        .distinct()
        .take(MAX_ADDRESSES)

    private fun isPublic(address: InetAddress): Boolean = when (address) {
        is Inet4Address -> !(address.isAnyLocalAddress || address.isLoopbackAddress || address.isLinkLocalAddress ||
            address.isSiteLocalAddress || address.isMulticastAddress ||
            (address.address[0].toInt() and 0xFF) == 100 && (address.address[1].toInt() and 0xC0) == 64)
        is Inet6Address -> !(address.isAnyLocalAddress || address.isLoopbackAddress || address.isLinkLocalAddress ||
            address.isSiteLocalAddress || address.isMulticastAddress || (address.address[0].toInt() and 0xFE) == 0xFC)
        else -> false
    }
}
