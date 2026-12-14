package org.phonebridge.platform;

import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InetSocketAddress;

public final class UdpRecoveryFixture {
    public static InetSocketAddress recover(int port) throws Exception {
        var destination = new InetSocketAddress(InetAddress.getByName("127.0.0.2"), port);
        try (var socket = new DatagramSocket(new InetSocketAddress("127.0.0.1", 0))) {
            var responders = UdpLanDiscovery.Companion.query(socket, destination, InetAddress::isLoopbackAddress);
            if (responders.size() != 1) throw new AssertionError("expected one candidate from the production UDP decoder");
            var candidate = responders.get(0);
            if (candidate.getPair().getPort() != 42736) throw new AssertionError("unexpected pairing port");
            return candidate.getBusiness();
        }
    }
}
