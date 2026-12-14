package org.phonebridge.platform

import android.net.Network
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketTimeoutException
import java.net.Socket
import java.security.SecureRandom
import java.util.concurrent.TimeUnit

internal data class LanBroadcast(val address: Inet4Address, val prefix: Int, val network: Network?) {
    fun target(): InetAddress {
        val bytes = address.address
        for (bit in prefix until 32) bytes[bit / 8] = (bytes[bit / 8].toInt() or (128 ushr (bit % 8))).toByte()
        return InetAddress.getByAddress(bytes)
    }

    fun includes(peer: InetAddress): Boolean = onSameSubnet(address, peer, prefix) && !peer.isMulticastAddress

}

internal data class LanDownstream private constructor(val address: InetAddress, val prefix: Int) {
    fun broadcast(): LanBroadcast? = (address as? Inet4Address)?.takeIf { prefix in 1..30 }
        ?.let { LanBroadcast(it, prefix, null) }

    companion object {
        private val interfacePrefixes = listOf("wlan", "swlan", "ap", "eth", "rndis")

        fun create(name: String, address: InetAddress, prefix: Int): LanDownstream? =
            if (prefix in 1..address.address.size * 8 && interfacePrefixes.any { name.startsWith(it) })
                LanDownstream(address, prefix) else null

        fun select(peer: InetAddress, links: List<LanDownstream>): LanSocketPath =
            links.filter { onSameSubnet(it.address, peer, it.prefix) }.maxByOrNull { it.prefix }
                ?.let { LanSocketPath(source = it.address) }
                ?: throw IOException("Endpoint is not on a local Wi-Fi, Ethernet or hotspot route")
    }
}

internal class LanSocketPath(val network: Network? = null, private val source: InetAddress? = null) {
    fun socket(): Socket = network?.socketFactory?.createSocket() ?: Socket()

    fun connect(socket: Socket, endpoint: InetSocketAddress, timeout: Int) {
        if (source != null) socket.bind(InetSocketAddress(source, 0))
        socket.connect(endpoint, timeout)
        if (source != null && socket.localAddress != source) throw IOException("LAN socket left the selected local interface")
    }
}

internal fun onSameSubnet(left: InetAddress, right: InetAddress, prefix: Int): Boolean {
    val a = left.address
    val b = right.address
    return a.size == b.size && prefix in 1..a.size * 8 && (0 until prefix).all { bit ->
        val mask = 128 ushr (bit % 8)
        (a[bit / 8].toInt() xor b[bit / 8].toInt()) and mask == 0
    }
}

internal data class DiscoveredLanHost(val pair: InetSocketAddress, val business: InetSocketAddress)

internal class UdpLanDiscovery(private val networks: LocalNetworks) {
    private var lastQuery: Long? = null
    private var cached = emptyList<DiscoveredLanHost>()

    @Synchronized
    fun discover(): List<DiscoveredLanHost> {
        val now = System.nanoTime()
        if (lastQuery?.let { now - it < TimeUnit.SECONDS.toNanos(8) } == true) return cached
        lastQuery = now
        val found = mutableListOf<DiscoveredLanHost>()
        val broadcasts = try { networks.broadcasts() } catch (_: IOException) { emptyList() }
        for (source in broadcasts.take(4)) {
            if (found.size >= 16) break
            try {
                DatagramSocket(null).use { socket ->
                    source.network?.bindSocket(socket)
                    socket.bind(InetSocketAddress(source.address, 0))
                    socket.broadcast = true
                    val target = InetSocketAddress(source.target(), PhoneLanLink.PAIR_PORT)
                    found.addAll(query(socket, target, source::includes))
                }
            } catch (_: IOException) {
                // Losing one interface must not erase the paths discovered on the others.
            } catch (_: SecurityException) {
                // The platform LAN grant may have been revoked between route lookup and send.
            }
        }
        cached = found.distinct().take(16)
        return cached
    }

    companion object {
        private const val SIZE = 32
        private val random = SecureRandom()

        fun query(socket: DatagramSocket, target: InetSocketAddress, local: (InetAddress) -> Boolean): List<DiscoveredLanHost> {
            val request = ByteArray(SIZE)
            val nonce = ByteArray(16).also(random::nextBytes)
            "PBDQ".toByteArray(Charsets.US_ASCII).copyInto(request)
            request[4] = 1
            nonce.copyInto(request, 8)
            socket.send(DatagramPacket(request, request.size, target))
            val found = linkedSetOf<DiscoveredLanHost>()
            val deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(420)
            val buffer = ByteArray(SIZE + 1)
            val packet = DatagramPacket(buffer, buffer.size)
            while (found.size < 16) {
                val timeLeft = deadline - System.nanoTime()
                if (timeLeft <= 0) break
                socket.soTimeout = TimeUnit.NANOSECONDS.toMillis(timeLeft).toInt().coerceAtLeast(1)
                packet.length = buffer.size
                try { socket.receive(packet) } catch (_: SocketTimeoutException) { break }
                if (packet.port != target.port || !local(packet.address)) continue
                decode(packet, nonce)?.let(found::add)
            }
            return found.toList()
        }

        private fun decode(packet: DatagramPacket, nonce: ByteArray): DiscoveredLanHost? {
            val bytes = packet.data
            if (packet.length != SIZE || String(bytes, 0, 4, Charsets.US_ASCII) != "PBDR" ||
                bytes[4] != 1.toByte() || (5..7).any { bytes[it] != 0.toByte() } ||
                nonce.indices.any { bytes[it + 8] != nonce[it] }
            ) return null
            val pair = port(bytes, 28)
            val business = port(bytes, 30)
            if (pair == 0 || business == 0) return null
            return DiscoveredLanHost(InetSocketAddress(packet.address, pair), InetSocketAddress(packet.address, business))
        }

        private fun port(data: ByteArray, offset: Int): Int =
            ((data[offset].toInt() and 255) shl 8) or (data[offset + 1].toInt() and 255)
    }
}
