package org.phonebridge.platform;

import java.io.BufferedReader;
import java.io.DataInputStream;
import java.io.IOException;
import java.io.PrintWriter;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Arrays;
import java.util.Base64;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.TimeUnit;
import java.util.regex.Pattern;
import java.security.KeyStore;
import java.security.MessageDigest;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import javax.net.ssl.KeyManager;
import javax.net.ssl.KeyManagerFactory;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;

/** Desktop-JVM fixture for the same exports declared by the Kotlin SDK bridge. */
public final class NativeSession {
    private native int abiVersionV1();
    private native int createV1(byte[] binding, long[] out);
    private native int createTransferV1(byte[] binding, int links, long[] out);
    private native int registerV1(long handle, SessionListener listener);
    private native int authenticatedV1(long handle, int link, long path);
    private native int disconnectV1(long handle, int link, long path);
    private native int receiveV1(long handle, int link, long path, byte[] bytes);
    private native int queueTransferFrameV1(long handle, int link, long path, byte[] bytes);
    private native int enqueueNotificationV1(long handle, byte[] bytes);
    private native int tickV1(long handle);
    private native int unregisterV1(long handle);
    private native int destroyV1(long handle);

    private record Event(int kind, int link, long path, byte[] bytes) { }

    public static void main(String[] args) throws Exception {
        System.load(Path.of(args[0]).toAbsolutePath().toString());
        Path vectors = Path.of(args[2]);
        NativeSession api = new NativeSession();
        require(api.abiVersionV1() == 0x00010000, "ABI version");
        if (args.length > 3 && args[3].equals("--lan")) {
            testLan(api, vectors, args);
            return;
        }
        if (args.length > 3 && args[3].equals("--transfer-lan")) {
            testTransferLan(api, args);
            return;
        }
        long[] out = {99};
        require(api.createV1(new byte[]{(byte) 0xff}, out) == -1 && out[0] == 0, "invalid binding clears handle");
        require(api.createV1("b-47".getBytes(StandardCharsets.UTF_8), out) == 0 && out[0] > 0, "create");
        long handle = out[0];
        LinkedBlockingQueue<Event> incoming = new LinkedBlockingQueue<>();
        require(api.registerV1(handle, (kind, link, path, bytes) -> {
            require(api.unregisterV1(handle) == -1, "reentrant unregister rejected");
            incoming.add(new Event(kind, link, path, bytes));
        }) == 0, "JNI listener registration");

        Process windows = new ProcessBuilder(Path.of(args[1]).toAbsolutePath().toString())
                .redirectError(ProcessBuilder.Redirect.INHERIT).start();
        try (BufferedReader rx = windows.inputReader(StandardCharsets.UTF_8);
             PrintWriter tx = new PrintWriter(windows.outputWriter(StandardCharsets.UTF_8), true)) {
            require("0".equals(rx.readLine()), "Windows session created");
            require("0".equals(exchange(tx, rx, "auth 1 1")), "Windows LAN opened");
            require("0".equals(exchange(tx, rx, "auth 1 2")), "Windows LAN replaced");
            require("-8".equals(exchange(tx, rx, "disconnect 1 1")), "Windows rejects old path");
            require(api.authenticatedV1(handle, 1, 1) == 0, "Android LAN opened");
            Event hello = next(incoming, 1, 1, 1);
            require("0".equals(exchange(tx, rx, receive(1, 2, hello.bytes))), "Windows accepts HELLO");
            Event reply = next(tx, rx, 1, 1, 2);
            require(api.receiveV1(handle, 1, 1, reply.bytes) == 0, "Android accepts HELLO_ACK");

            require(api.enqueueNotificationV1(handle, Files.readAllBytes(vectors.resolve("notification-body.json"))) == 0,
                    "enqueue shared notification body");
            require(api.tickV1(handle) == 0, "first send tick");
            Event first = next(incoming, 1, 1, 1);
            require("0".equals(exchange(tx, rx, receive(1, 2, first.bytes))), "incoming notification");
            Event dropped = next(tx, rx, 1, 1, 2);
            Event shown = next(tx, rx, 2, 1, 2);
            String fullNotification = new String(shown.bytes, StandardCharsets.UTF_8);
            require(fullNotification.contains("\"otp\":\"002718\""), "leading zero preserved");
            var id = Pattern.compile("\"messageId\":\"([0-9a-f-]+)\"").matcher(fullNotification);
            require(id.find(), "synthetic message ID in notification");

            Thread.sleep(1100);
            require(api.tickV1(handle) == 0, "retry tick");
            Event retry = next(incoming, 1, 1, 1);
            require(Arrays.equals(first.bytes, retry.bytes), "same ID, epoch and sequence on retry");
            require("0".equals(exchange(tx, rx, receive(1, 2, retry.bytes))), "retried notification");
            Event ack = next(tx, rx, 1, 1, 2);
            require(Arrays.equals(dropped.bytes, ack.bytes), "identical ACK on retry");
            require(api.receiveV1(handle, 1, 1, ack.bytes) == 0, "ACK received by Android");
            next(incoming, 3, 1, 1);
            require(api.tickV1(handle) == 0 && incoming.isEmpty(), "no additional Android sends after ACK");

            require("0".equals(exchange(tx, rx, "auth 2 3")), "Windows activates fresh test path");
            byte[] incompatible = Files.readAllBytes(vectors.resolve("incompatibleHello.bin"));
            require("-7".equals(exchange(tx, rx, receive(2, 3, incompatible))), "Windows high major status");
            Event version = next(tx, rx, 1, 2, 3); // A duplicate card here would interrupt the expected order.
            require(Arrays.equals(version.bytes, Files.readAllBytes(vectors.resolve("versionError.bin"))),
                    "exact shared version error bytes");
            require(api.authenticatedV1(handle, 2, 2) == 0, "Android activates fresh test path");
            next(incoming, 1, 2, 2);
            require(api.receiveV1(handle, 2, 2, version.bytes) == -7, "Android high major status");
            require(incoming.isEmpty(), "no version error reply loop");
            require("0 -5".equals(exchange(tx, rx, "close")), "Windows unregister barrier");
            require(windows.waitFor(5, TimeUnit.SECONDS) && windows.exitValue() == 0, "Windows child exits");
            System.out.printf("event=%s received=2 firstNotification=1 ackFrames=2 acked=1 pending=0%n", id.group(1));
        } finally {
            if (windows.isAlive()) windows.destroy();
            require(api.unregisterV1(handle) == 0, "Android unregister barrier");
            require(api.disconnectV1(handle, 1, 1) == -5, "closed Android session");
            require(api.destroyV1(handle) == 0 && api.destroyV1(handle) == -4, "Android handle retirement");
        }
        testListenerFailure(api);
    }

    private static void testLan(NativeSession api, Path vectors, String[] args) throws Exception {
        boolean moved = args.length > 7 && args[7].equals("--move-address");
        var child = new ProcessBuilder(args[1], args[5], moved ? "--move-address" : "--default")
                .redirectError(ProcessBuilder.Redirect.INHERIT).start();
        long[] out = new long[1];
        require(api.createV1("b-47".getBytes(StandardCharsets.UTF_8), out) == 0, "create LAN JNI session");
        long handle = out[0];
        var events = new LinkedBlockingQueue<Event>();
        try (var stdout = child.inputReader(StandardCharsets.UTF_8)) {
            require(api.registerV1(handle, (kind, link, path, bytes) -> events.add(new Event(kind, link, path, bytes))) == 0,
                    "register LAN callbacks");
            String line = stdout.readLine();
            require(line != null, "Windows receiver starts");
            var endpoint = line.split(" ");
            int port = Integer.parseInt(endpoint[0]);
            var initial = new InetSocketAddress(InetAddress.getByName("127.0.0.1"), port);
            byte[] fingerprint = Base64.getDecoder().decode(endpoint[1]);
            String[] protocols = args.length > 6 && args[6].equals("--tls12")
                    ? new String[]{"TLSv1.2"} : new String[]{"TLSv1.2", "TLSv1.3"};
            try (var missingIdentity = socket(initial, fingerprint, null, protocols)) {
                try {
                    missingIdentity.startHandshake();
                    require(missingIdentity.getInputStream().read() < 0, "anonymous peer must not receive any wire data");
                } catch (IOException expected) {
                    // The client can observe rejection during the handshake or on its first read.
                }
            }

            char[] password = "phonebridge-test".toCharArray();
            var keyStore = KeyStore.getInstance("PKCS12");
            try (var file = Files.newInputStream(Path.of(args[4]))) {
                keyStore.load(file, password);
            }
            var keys = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm());
            keys.init(keyStore, password);
            byte[] first;
            byte[] ack;
            try (var connection = openLan(api, handle, events, initial, fingerprint, keys.getKeyManagers(), protocols, 1)) {
                var body = Files.readAllBytes(vectors.resolve("notification-body.json"));
                require(api.enqueueNotificationV1(handle, body) == 0 && api.tickV1(handle) == 0, "send JNI notification");
                first = next(events, 1, 1, 1).bytes;
                connection.getOutputStream().write(first);
                ack = readLanFrame(connection);
                // The fixture observes and discards this ACK before it reaches the Rust sender.
            }
            require(api.disconnectV1(handle, 1, 1) == 0, "first connection closed");
            InetSocketAddress recovered = initial;
            if (moved) {
                int discoveryPort = Integer.parseInt(stdout.readLine());
                try (var stale = new Socket()) {
                    try {
                        stale.connect(initial, 500);
                        require(false, "previous TCP address must be stale");
                    } catch (IOException expected) {
                        // The only next address will come from the UDP responder, with mDNS absent.
                    }
                }
                recovered = (InetSocketAddress) Class.forName("org.phonebridge.platform.UdpRecoveryFixture")
                        .getMethod("recover", int.class).invoke(null, discoveryPort);
                require(recovered.getPort() == port && !recovered.getAddress().equals(initial.getAddress()),
                        "UDP returns relocated business endpoint");
                System.out.printf("stale=%s recovered=%s mdns=absent discovery=udp%n",
                        initial.getAddress().getHostAddress(), recovered.getAddress().getHostAddress());
            }
            Thread.sleep(1100);
            try (var connection = openLan(api, handle, events, recovered, fingerprint, keys.getKeyManagers(), protocols, 2)) {
                require(api.tickV1(handle) == 0, "retry tick on new TLS connection");
                var retry = next(events, 1, 1, 2).bytes;
                require(Arrays.equals(first, retry), "resend preserves the original event ID, sequence and epochs");
                connection.getOutputStream().write(retry);
                var duplicateAck = readLanFrame(connection);
                require(Arrays.equals(ack, duplicateAck), "receiver ACKs retransmission with identical identifiers");
                require(api.receiveV1(handle, 1, 2, duplicateAck) == 0, "Rust sender accepts second ACK");
                next(events, 3, 1, 2);
                Thread.sleep(1100);
                require(api.tickV1(handle) == 0 && events.poll(250, TimeUnit.MILLISECONDS) == null, "no retry after ACK");
                for (String outcome : new String[]{"CARD_REQUESTED", "PHONE_UNLOCKED", "DESKTOP_DND"}) {
                    String token = java.util.UUID.randomUUID().toString();
                    String body = "{\"appId\":\"org.phonebridge.m0\",\"appName\":\"PhoneBridge\",\"testId\":\"" +
                            token + "\",\"suppressPopup\":" + outcome.equals("PHONE_UNLOCKED") + "}";
                    require(api.enqueueNotificationV1(handle, body.getBytes(StandardCharsets.UTF_8)) == 0 &&
                            api.tickV1(handle) == 0, "enqueue delivery test");
                    byte[] sent = next(events, 1, 1, 2).bytes;
                    connection.getOutputStream().write(sent);
                    require(api.receiveV1(handle, 1, 2, readLanFrame(connection)) == 0, "delivery ACK");
                    next(events, 3, 1, 2);
                    byte[] report = readLanFrame(connection);
                    require(api.receiveV1(handle, 1, 2, report) == 0, "compatible followup ACK");
                    String reply = transferJson(report);
                    require(token.equals(field(reply, "testId")) && outcome.equals(field(reply, "popupResult")) &&
                            field(reply, "messageId").equals(field(transferJson(sent), "messageId")), "correlated popup result");
                }
                System.out.println("Test notifications: confirmed card request, phone-unlocked suppression and desktop DND.");
            }
            var receipt = new String(first, 5, first.length - 5, StandardCharsets.UTF_8);
            var id = Pattern.compile("\"messageId\":\"([0-9a-f-]+)\"").matcher(receipt);
            var seq = Pattern.compile("\"seq\":([0-9]+)").matcher(receipt);
            require(id.find() && seq.find(), "synthetic identifiers");
            require(child.waitFor(8, TimeUnit.SECONDS) && child.exitValue() == 0, "desktop transport and inbox fixture pass");
            System.out.println(stdout.readLine());
            System.out.printf("event=%s seq=%s received=2 ackFrames=2 acked=1 pending=0 unauthenticated=rejected%n", id.group(1), seq.group(1));
        } finally {
            if (child.isAlive()) child.destroyForcibly();
            require(api.unregisterV1(handle) == 0 && api.destroyV1(handle) == 0, "close LAN JNI session");
        }
    }

    private static SSLSocket openLan(NativeSession api, long handle, LinkedBlockingQueue<Event> events,
                                     InetSocketAddress endpoint, byte[] fingerprint, KeyManager[] keys, String[] protocols, long path)
            throws Exception {
        SSLSocket connection = socket(endpoint, fingerprint, keys, protocols);
        try {
            connection.startHandshake();
            require(protocols.length != 1 || connection.getSession().getProtocol().equals(protocols[0]),
                    "requested TLS version is actually negotiated");
            require(connection.getSession().getLocalCertificates() != null, "client identity used");
            require(api.authenticatedV1(handle, 1, path) == 0, "JNI notified only after mutual TLS");
            connection.getOutputStream().write(next(events, 1, 1, path).bytes);
            require(api.receiveV1(handle, 1, path, readLanFrame(connection)) == 0, "validated HELLO_ACK");
            System.out.printf("path=%d protocol=%s cipher=%s%n", path, connection.getSession().getProtocol(),
                    connection.getSession().getCipherSuite());
            return connection;
        } catch (Exception | AssertionError error) {
            connection.close();
            throw error;
        }
    }

    private record TransferFixture(NativeSession api, long handle, LinkedBlockingQueue<Event> events,
                                   InetSocketAddress endpoint, byte[] pin, KeyManager[] keys,
                                   String androidEpoch, String windowsEpoch) {
        private static final String BINDING = "synthetic-m2-transfer";
        private static final String[] PROTOCOLS = {"TLSv1.2", "TLSv1.3"};

        byte[] control(String type, String batch, String item, String fields) {
            var json = ("{\"v\":1,\"type\":\"%s\",\"bindingId\":\"%s\",\"senderEpoch\":\"%s\","
                    + "\"receiverEpoch\":\"%s\",\"batchId\":\"%s\",\"transferId\":\"%s\"%s}")
                    .formatted(type, BINDING, androidEpoch, windowsEpoch, batch, item, fields);
            var payload = json.getBytes(StandardCharsets.UTF_8);
            return java.nio.ByteBuffer.allocate(payload.length + 5).putInt(payload.length + 1)
                    .put((byte) 1).put(payload).array();
        }

        void send(SSLSocket connection, String type, String batch, String item, String fields) throws Exception {
            require(api.queueTransferFrameV1(handle, 1, 1, control(type, batch, item, fields)) == 0, "JNI outbound " + type);
            connection.getOutputStream().write(next(events, 1, 1, 1).bytes);
        }

        String receive(SSLSocket connection, String type) throws Exception {
            require(api.receiveV1(handle, 1, 1, readLanFrame(connection)) == 0, "JNI inbound " + type);
            var frame = transferJson(next(events, 4, 1, 1).bytes);
            require(field(frame, "type").equals(type), "expected " + type);
            return frame;
        }

        SSLSocket openData(SSLSocket control, String batch, String item) throws Exception {
            var grant = receive(control, "DATA_GRANT");
            require(field(grant, "batchId").equals(batch) && field(grant, "transferId").equals(item), "data grant item");
            require(number(grant, "port") == endpoint.getPort(), "data socket uses authenticated peer address and port");
            var data = socket(endpoint, pin, keys, PROTOCOLS);
            try {
                data.setSoTimeout(15000);
                data.startHandshake();
                require(data.getSession().getLocalCertificates() != null, "data connection client identity");
                data.getOutputStream().write(control("DATA_OPEN", batch, item, ",\"token\":\"" + field(grant, "token") + "\""));
                var ack = transferJson(readLanFrame(data));
                require(field(ack, "type").equals("DATA_OPEN_OK") && field(ack, "bindingId").equals(BINDING)
                        && field(ack, "senderEpoch").equals(windowsEpoch) && field(ack, "receiverEpoch").equals(androidEpoch)
                        && field(ack, "batchId").equals(batch) && field(ack, "transferId").equals(item), "data open ACK context");
                return data;
            } catch (Exception | AssertionError error) {
                data.close();
                throw error;
            }
        }

        static String stream(SSLSocket data, String item, long size, boolean sending, java.io.OutputStream target) throws Exception {
            var digest = MessageDigest.getInstance("SHA-256");
            var uuid = java.util.UUID.fromString(item);
            var frame = new byte[262144 + 29];
            var view = java.nio.ByteBuffer.wrap(frame);
            var input = new DataInputStream(data.getInputStream());
            var output = data.getOutputStream();
            if (sending) Arrays.fill(frame, 29, frame.length, (byte) 0x41);
            for (long offset = 0; offset < size;) {
                int count = (int) Math.min(size - offset, frame.length - 29);
                if (sending) {
                    view.clear();
                    view.putInt(25 + count).put((byte) 2).putLong(uuid.getMostSignificantBits())
                            .putLong(uuid.getLeastSignificantBits()).putLong(offset);
                    output.write(frame, 0, 29 + count);
                } else {
                    input.readFully(frame, 0, 29 + count);
                    view.clear();
                    require(view.getInt() == 25 + count && view.get() == 2 && view.getLong() == uuid.getMostSignificantBits()
                            && view.getLong() == uuid.getLeastSignificantBits() && view.getLong() == offset, "data-frame layout and 64-bit offset");
                }
                digest.update(frame, 29, count);
                if (target != null) target.write(frame, 29, count);
                offset += count;
            }
            return java.util.HexFormat.of().formatHex(digest.digest());
        }
    }

    private static void testTransferLan(NativeSession api, String[] args) throws Exception {
        long size = Long.parseLong(args[6]);
        var directory = args.length > 7 ? Path.of(args[7]) : null;
        var childCommand = new java.util.ArrayList<>(java.util.List.of(args[1], args[5], args[6]));
        if (directory != null) childCommand.add(directory.toString());
        var child = new ProcessBuilder(childCommand).redirectError(ProcessBuilder.Redirect.INHERIT).start();
        long[] out = {99};
        var binding = TransferFixture.BINDING.getBytes(StandardCharsets.UTF_8);
        require(api.createTransferV1(binding, 4, out) == -1 && out[0] == 0, "unknown transfer support rejected");
        require(api.createTransferV1(binding, 1, out) == 0, "JNI creates opt-in LAN transfer session");
        long handle = out[0];
        var events = new LinkedBlockingQueue<Event>();
        try (var stdout = child.inputReader(StandardCharsets.UTF_8)) {
            require(api.registerV1(handle, (kind, link, path, bytes) -> events.add(new Event(kind, link, path, bytes))) == 0,
                    "register transfer callbacks");
            var line = stdout.readLine();
            require(line != null, "desktop transfer fixture started");
            var address = line.split(" ");
            var endpoint = new InetSocketAddress("127.0.0.1", Integer.parseInt(address[0]));
            var pin = Base64.getDecoder().decode(address[1]);
            var password = "phonebridge-test".toCharArray();
            var store = KeyStore.getInstance("PKCS12");
            try (var file = Files.newInputStream(Path.of(args[4]))) { store.load(file, password); }
            var manager = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm());
            manager.init(store, password);
            var keys = manager.getKeyManagers();
            try (var control = socket(endpoint, pin, keys, TransferFixture.PROTOCOLS)) {
                control.setSoTimeout(directory == null ? 15000 : 120000);
                control.startHandshake();
                require(control.getSession().getLocalCertificates() != null && api.authenticatedV1(handle, 1, 1) == 0,
                        "notify native controller after mutual TLS");
                control.getOutputStream().write(next(events, 1, 1, 1).bytes);
                var helloAck = readLanFrame(control);
                var hello = transferJson(helloAck);
                require(hello.contains("\"LAN_TRANSFER\"") && api.receiveV1(handle, 1, 1, helloAck) == 0, "native LAN capability negotiated");
                var fixture = new TransferFixture(api, handle, events, endpoint, pin, keys,
                        field(hello, "senderEpoch"), field(hello, "receiverEpoch"));
                var batch = java.util.UUID.randomUUID().toString();
                var item = java.util.UUID.randomUUID().toString();
                fixture.send(control, "OFFER", batch, item, (",\"itemCount\":1,\"itemIndex\":0,\"kind\":\"FILE\","
                        + "\"displayName\":\"synthetic.bin\",\"mimeType\":\"application/octet-stream\","
                        + "\"totalBytes\":%d,\"batchTotalBytes\":%d,\"seekable\":true").formatted(size, size));
                require(number(fixture.receive(control, "ACCEPT"), "offset") == 0, "outgoing accepted");
                String hash;
                try (var data = fixture.openData(control, batch, item)) { hash = TransferFixture.stream(data, item, size, true, null); }
                require(number(fixture.receive(control, "PROGRESS"), "offset") == size, "outgoing progress");
                fixture.send(control, "FINISH", batch, item, receiptFields(size, hash));
                require(receipt(fixture.receive(control, "COMMITTED"), size, hash), "receiver committed exact outgoing data");

                var offer = fixture.receive(control, "OFFER");
                require(number(offer, "totalBytes") == size, "incoming offered size");
                batch = field(offer, "batchId");
                item = field(offer, "transferId");
                fixture.send(control, "ACCEPT", batch, item, ",\"offset\":0");
                var staged = directory == null ? null : Files.createTempFile(directory, "phonebridge-jvm-", ".part");
                var published = staged == null ? null : staged.resolveSibling(staged.getFileName().toString().replace(".part", ".bin"));
                boolean fileMoved = false;
                try {
                    try (var data = fixture.openData(control, batch, item);
                         var writer = staged == null ? null : Files.newOutputStream(staged)) {
                        hash = TransferFixture.stream(data, item, size, false, writer);
                    }
                    fixture.send(control, "PROGRESS", batch, item, ",\"offset\":" + size);
                    require(receipt(fixture.receive(control, "FINISH"), size, hash), "incoming bytes match sender digest");
                    if (staged != null) {
                        require(Files.size(staged) == size && hash.equals(hashFile(staged)), "persisted JVM fixture file size and digest");
                        Files.move(staged, published);
                        fileMoved = true;
                        System.out.printf("JVM_PUBLICATION size=%d verified=sha256%n", size);
                    }
                    fixture.send(control, "COMMITTED", batch, item, receiptFields(size, hash));
                } finally {
                    if (staged != null) {
                        Files.deleteIfExists(staged);
                        if (fileMoved) Files.deleteIfExists(published);
                    }
                }
                System.out.printf("TLS=%s JavaMaxHeapBytes=%d%n", control.getSession().getProtocol(), Runtime.getRuntime().maxMemory());
            }
            for (String result; (result = stdout.readLine()) != null;) System.out.println(result);
            require(child.waitFor(10, TimeUnit.SECONDS) && child.exitValue() == 0, "Windows transfer fixture exits successfully");
        } finally {
            if (child.isAlive() && !child.waitFor(2, TimeUnit.SECONDS)) child.destroyForcibly();
            require(api.unregisterV1(handle) == 0 && api.destroyV1(handle) == 0, "close native transfer host");
        }
    }

    private static String hashFile(Path file) throws Exception {
        var hash = MessageDigest.getInstance("SHA-256");
        try (var input = new java.security.DigestInputStream(Files.newInputStream(file), hash)) {
            input.transferTo(java.io.OutputStream.nullOutputStream());
        }
        return java.util.HexFormat.of().formatHex(hash.digest());
    }

    private static String transferJson(byte[] frame) {
        return new String(frame, 5, frame.length - 5, StandardCharsets.UTF_8);
    }

    private static String field(String json, String key) {
        var match = Pattern.compile("\"" + key + "\"\\s*:\\s*\"([^\"]*)\"").matcher(json);
        require(match.find(), "transfer field " + key);
        return match.group(1);
    }

    private static long number(String json, String key) {
        var match = Pattern.compile("\"" + key + "\"\\s*:\\s*([0-9]+)").matcher(json);
        require(match.find(), "integer field " + key);
        return Long.parseLong(match.group(1));
    }

    private static String receiptFields(long size, String hash) {
        return ",\"sizeBytes\":%d,\"sha256\":\"%s\"".formatted(size, hash);
    }

    private static boolean receipt(String message, long size, String hash) {
        return number(message, "sizeBytes") == size && field(message, "sha256").equals(hash);
    }

    private static SSLSocket socket(InetSocketAddress endpoint, byte[] fingerprint, KeyManager[] keys, String[] protocols) throws Exception {
        var tls = SSLContext.getInstance("TLS");
        tls.init(keys, new TrustManager[]{new X509TrustManager() {
            public X509Certificate[] getAcceptedIssuers() { return new X509Certificate[0]; }
            public void checkClientTrusted(X509Certificate[] chain, String type) throws CertificateException {
                throw new CertificateException("client validation on initiator");
            }
            public void checkServerTrusted(X509Certificate[] chain, String type) throws CertificateException {
                try {
                    require(chain.length == 1, "one pinned desktop certificate");
                    chain[0].checkValidity();
                    var actual = MessageDigest.getInstance("SHA-256").digest(chain[0].getPublicKey().getEncoded());
                    require(MessageDigest.isEqual(actual, fingerprint), "Java SPKI digest matches Windows pin");
                } catch (Exception error) {
                    throw new CertificateException(error);
                }
            }
        }}, null);
        var connection = (SSLSocket) tls.getSocketFactory().createSocket(endpoint.getAddress(), endpoint.getPort());
        connection.setEnabledProtocols(protocols);
        connection.setSoTimeout(5000);
        return connection;
    }

    private static byte[] readLanFrame(SSLSocket connection) throws IOException {
        var input = new DataInputStream(connection.getInputStream());
        int length = input.readInt();
        require(length >= 2 && length <= 32769, "sane LAN control frame length");
        var frame = new byte[length + 4];
        java.nio.ByteBuffer.wrap(frame).putInt(length);
        input.readFully(frame, 4, length);
        require(frame[4] == 1, "LAN control kind");
        return frame;
    }

    private static void testListenerFailure(NativeSession api) throws Exception {
        long[] out = new long[1];
        require(api.createV1("b-47".getBytes(StandardCharsets.UTF_8), out) == 0, "create listener failure session");
        long handle = out[0];
        try {
            require(api.registerV1(handle, (kind, link, path, bytes) -> {
                throw new IllegalStateException("synthetic listener failure");
            }) == 0, "register listener failure session");
            require(api.authenticatedV1(handle, 1, 1) == 0, "schedule listener failure");
            long deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(3);
            int status;
            do {
                status = api.tickV1(handle);
                if (status == 0) Thread.sleep(10);
            } while (status == 0 && System.nanoTime() < deadline);
            require(status == -2, "host sees platform failure after callback exception");
        } finally {
            require(api.destroyV1(handle) == 0, "callback context released");
        }
    }

    private static Event next(LinkedBlockingQueue<Event> events, int kind, int link, long path) throws Exception {
        return checked(events.poll(3, TimeUnit.SECONDS), kind, link, path);
    }

    private static Event next(PrintWriter tx, BufferedReader rx, int kind, int link, long path) throws Exception {
        String[] line = exchange(tx, rx, "event").split(" ", 4);
        require(line.length == 4, "Windows callback timed out");
        return checked(new Event(Integer.parseInt(line[0]), Integer.parseInt(line[1]), Long.parseLong(line[2]),
                Base64.getDecoder().decode(line[3])), kind, link, path);
    }

    private static Event checked(Event event, int kind, int link, long path) {
        require(event != null && event.kind == kind && event.link == link && event.path == path, "callback order and path");
        return event;
    }

    private static String receive(int link, long path, byte[] frame) {
        return "receive " + link + " " + path + " " + Base64.getEncoder().encodeToString(frame);
    }

    private static String exchange(PrintWriter tx, BufferedReader rx, String command) throws Exception {
        tx.println(command);
        String line = rx.readLine();
        require(line != null, "Windows fixture closed unexpectedly");
        return line;
    }

    private static void require(boolean condition, String label) {
        if (!condition) throw new AssertionError(label);
    }
}
