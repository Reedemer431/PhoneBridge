package org.phonebridge.platform

import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketAddress
import java.net.SocketTimeoutException
import org.junit.Assert.*
import org.junit.Test

class OrdinaryLanDiscoveryTest {
    @Test
    fun manualHotspotDiscoversOnApInterface() = checkTopology("manual-hotspot", "ap0", "192.0.2.1", 24, "192.0.2.22", "192.0.2.255")

    @Test
    fun tetheredUsbDiscoversOnRndisInterface() = checkTopology("usb-rndis", "rndis0", "198.51.100.1", 28, "198.51.100.6", "198.51.100.15")

    private fun checkTopology(label: String, nic: String, address: String, prefix: Int, peer: String, directedBroadcast: String) {
        val local = ip(address)
        val pc = ip(peer)
        val outside = ip("203.0.113.4")
        val link = checkNotNull(LanDownstream.create(nic, local, prefix))
        val unrelated = checkNotNull(LanDownstream.create("eth0", outside, 24))
        assertNull(LanDownstream.create("rmnet0", local, prefix))
        val source = checkNotNull(link.broadcast())
        assertEquals(ip(directedBroadcast), source.target())
        val destination = InetSocketAddress(source.target(), PhoneLanLink.PAIR_PORT)
        val found = DiscoverySocket(pc, outside).use { udp ->
            UdpLanDiscovery.query(udp, destination, source::includes).also { assertEquals(destination, udp.sentTo) }
        }.single()
        assertEquals(InetSocketAddress(pc, PhoneLanLink.PAIR_PORT), found.pair)
        assertEquals(InetSocketAddress(pc, PhoneLanLink.BUSINESS_PORT), found.business)
        val path = LanDownstream.select(found.business.address, listOf(unrelated, link))
        assertNull(path.network) // Hotspot and RNDIS downstream addresses can have no Network object.
        BoundSocket(local).use { tcp ->
            path.connect(tcp, found.business, 3000)
            assertEquals(listOf("bind", "connect", "verify"), tcp.events)
            assertEquals(InetSocketAddress(local, 0), tcp.boundAt)
        }
        BoundSocket(outside).use { tcp -> assertThrows(IOException::class.java) { path.connect(tcp, found.business, 3000) } }
        assertThrows(IOException::class.java) { LanDownstream.select(outside, listOf(link)) }
        println("ordinary LAN topology=$label interface=$nic prefix=$address/$prefix broadcast=$directedBroadcast discovery=nonce-verified peer=$peer offSubnet=rejected tcp=bind-connect-verify")
    }

    private class DiscoverySocket(private val peer: InetAddress, private val outside: InetAddress) : DatagramSocket(null as SocketAddress?) {
        var sentTo: SocketAddress? = null
        private lateinit var response: ByteArray
        private var reads = 0

        override fun send(packet: DatagramPacket) {
            sentTo = packet.socketAddress
            assertEquals("PBDQ", String(packet.data, 0, 4, Charsets.US_ASCII))
            response = packet.data.copyOf().apply {
                this[3] = 'R'.code.toByte()
                this[28] = (PhoneLanLink.PAIR_PORT shr 8).toByte()
                this[29] = PhoneLanLink.PAIR_PORT.toByte()
                this[30] = (PhoneLanLink.BUSINESS_PORT shr 8).toByte()
                this[31] = PhoneLanLink.BUSINESS_PORT.toByte()
            }
        }

        override fun receive(packet: DatagramPacket) {
            if (reads == 3) throw SocketTimeoutException()
            val bytes = response.copyOf()
            if (reads == 1) bytes[8] = (bytes[8].toInt() xor 1).toByte()
            bytes.copyInto(packet.data)
            packet.length = bytes.size
            packet.address = if (reads == 0) outside else peer
            packet.port = PhoneLanLink.PAIR_PORT
            reads++
        }
    }

    private class BoundSocket(private val local: InetAddress) : Socket() {
        val events = mutableListOf<String>()
        var boundAt: SocketAddress? = null
        override fun bind(endpoint: SocketAddress) { events += "bind"; boundAt = endpoint }
        override fun connect(endpoint: SocketAddress, timeout: Int) { events += "connect" }
        override fun getLocalAddress(): InetAddress { events += "verify"; return local }
    }

    private fun ip(text: String): InetAddress = InetAddress.getByName(text)
}
