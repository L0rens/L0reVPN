package io.lorevpn

import java.net.IDN
import java.net.InetAddress
import java.net.UnknownHostException
import kotlinx.coroutines.*

internal object SiteRoutes {
    fun normalize(input: String): String? {
        val raw = input.trim().lowercase().removePrefix("https://").removePrefix("http://")
            .substringBefore('/').substringBefore('?').substringBefore('#').trimEnd('.')
        val ascii = runCatching { IDN.toASCII(raw, IDN.USE_STD3_ASCII_RULES) }.getOrNull() ?: return null
        if (ascii.length !in 3..253 || '.' !in ascii || ascii.substringAfterLast('.').none(Char::isLetter)) return null
        return ascii.lowercase()
    }

    // Only carve exact host addresses out of the default routes. A lookup failure keeps the
    // site in the tunnel. Never broaden a bypass to cover a CDN's whole subnet.
    suspend fun resolve(names: Set<String>): Set<InetAddress> = coroutineScope {
        names.mapNotNull(::normalize).distinct().take(20).map { host ->
            async(Dispatchers.IO) {
                try { InetAddress.getAllByName(host).toList() }
                catch (_: UnknownHostException) { emptyList() }
            }
        }.awaitAll().flatten().filterNot {
            it.isAnyLocalAddress || it.isLoopbackAddress || it.isSiteLocalAddress ||
                it.isLinkLocalAddress || it.isMulticastAddress ||
                (it.address.size == 16 && (it.address[0].toInt() and 254) == 252) ||
                it.hostAddress in setOf("1.1.1.1", "1.0.0.1")
        }.toSet()
    }

    fun allowed(routes: String, bypass: Set<InetAddress>): String {
        if (bypass.isEmpty()) return routes
        val output = mutableListOf<String>()
        fun walk(prefix: ByteArray, bits: Int, excluded: List<ByteArray>) {
            if (excluded.isEmpty()) {
                if (output.size >= 768) throw ApiFailure(400, "site_route_limit")
                output.add(InetAddress.getByAddress(prefix).hostAddress + "/" + bits)
                return
            }
            if (bits == prefix.size * 8) return
            val index = bits / 8
            val bit = 128 shr (bits % 8)
            val (zero, one) = excluded.partition { (it[index].toInt() and bit) == 0 }
            walk(prefix, bits + 1, zero)
            val right = prefix.copyOf()
            right[index] = (right[index].toInt() or bit).toByte()
            walk(right, bits + 1, one)
        }
        for (route in routes.split(',').map(String::trim)) {
            val size = when (route) {
                "0.0.0.0/0" -> 4
                "::/0" -> 16
                else -> { output.add(route); continue }
            }
            val addresses = bypass.map { it.address }.filter { it.size == size }
            if (addresses.isEmpty()) output.add(route) else walk(ByteArray(size), 0, addresses)
        }
        return output.joinToString(", ")
    }
}
