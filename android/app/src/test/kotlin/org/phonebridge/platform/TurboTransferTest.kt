package org.phonebridge.platform

import org.junit.Assert.*
import org.junit.Test
import java.io.Closeable
import java.io.File
import java.io.IOException
import java.nio.ByteBuffer
import java.util.UUID
import java.util.concurrent.FutureTask
import java.util.concurrent.TimeUnit

class TurboTransferTest {
    private val hello = LanHello("a", "b", listOf("RFCOMM_SMALL_TRANSFER", "WIFI_DIRECT_BOOTSTRAP"))
    private val radio = PhoneRoute.Kind.RFCOMM
    private val limit = PhoneTransfers.SMALL_LIMIT

    @Test fun negotiatedEndRequiresTheExactIdentityAndFinalOffset() {
        val uuid = UUID.randomUUID()
        val frame = ByteArray(29)
        TransferWire.writeBlockHeader(frame, uuid, 17, 0)
        frame[4] = 4
        fun read(id: UUID, offset: Long, enabled: Boolean) = TransferWire.read(
            java.io.DataInputStream(frame.inputStream()), ByteArray(29), id, offset, ByteArray(4096), true, enabled)
        assertEquals(-2, read(uuid, 17, true))
        assertThrows(TransferFailure::class.java) { read(uuid, 17, false) }
        assertThrows(TransferFailure::class.java) { read(uuid, 18, true) }
        assertThrows(TransferFailure::class.java) { read(UUID.randomUUID(), 17, true) }
        frame[3] = 26
        assertThrows(TransferFailure::class.java) { read(uuid, 17, true) }
    }

    @Test fun priorityUsesWholeBatchAndNeverOverridesRadioAdmission() {
        assertEquals(1, PhoneTransfers.priority(true, limit + 1))
        assertEquals(1, PhoneTransfers.priority(false, 262143))
        assertEquals(2, PhoneTransfers.priority(false, 262144))
        assertEquals(2, PhoneTransfers.priority(false, limit))
        for (total in listOf(null, limit + 1)) {
            assertEquals(3, PhoneTransfers.priority(false, total))
            assertNull(PhoneTransfers.selectRoute(total, null, radio))
        }
    }

    @Test fun highSpeedWinsForTextPhotosLargeAndUnknownBatches() {
        for (high in listOf(PhoneRoute.Kind.LAN, PhoneRoute.Kind.DIRECT)) {
            for (size in listOf(0L, 1L, 262_144L, limit, limit + 1, null)) {
                assertEquals(high, PhoneTransfers.selectRoute(size, high, radio))
            }
        }
        assertEquals(radio, PhoneTransfers.selectRoute(limit, null, radio))
        assertNull(PhoneTransfers.selectRoute(limit + 1, null, radio))
        assertNull(PhoneTransfers.selectRoute(null, null, radio))
    }

    @Test fun onlyEligibleMediumBatchesWaitAndDeadlineIsInclusiveForFallback() {
        assertFalse(PhoneTransfers.turboEligible(262_143, hello))
        assertTrue(PhoneTransfers.turboEligible(262_144, hello))
        assertTrue(PhoneTransfers.turboEligible(limit, hello))
        assertFalse(PhoneTransfers.turboEligible(limit + 1, hello))
        assertFalse(PhoneTransfers.turboEligible(null, hello))
        assertFalse(PhoneTransfers.turboEligible(limit, hello.copy(capabilities = listOf("RFCOMM_SMALL_TRANSFER"))))
        assertEquals(6_500L, PhoneTransfers.TURBO_WAIT_MS)
        val race = PhoneTransfers.TurboRace(10_000)
        assertTrue(race.waiting(13_500))
        assertTrue(race.waiting(16_499))
        assertFalse(race.waiting(16_500))
    }

    @Test fun pipelineLimitsInflightDataAndCoalescesProgressRelativeToResumeCheckpoint() {
        val flow = RfcommFlow(true)
        assertEquals(2, flow.windowBlocks(true))
        assertEquals(8, flow.windowBlocks(false))
        assertEquals(1, RfcommFlow(false).windowBlocks(true))
        val base = 27L
        val n = flow.blockSize.toLong()
        assertEquals(16_384L, n)
        for (i in 0..8) {
            assertEquals(i < 8, flow.canSend(base + n * i, base, audio = false))
            assertEquals(i < 2, flow.canSend(base + n * i, base, audio = true))
        }
        assertTrue(flow.acknowledges(base + 8 * n, base, base + 2 * n))
        assertFalse(flow.acknowledges(base + 8 * n, base, base))
        assertFalse(flow.acknowledges(base + 8 * n, base, base + 8 * n + 1))
        assertTrue(flow.canSend(base + 8 * n, base + 2 * n, audio = false))
        assertFalse(flow.shouldReport(base + n, base, 100_000))
        assertTrue(flow.shouldReport(base + 2 * n, base, 100_000))
        assertTrue(flow.shouldReport(base + 1, base, base + 1))
        val legacy = RfcommFlow(false)
        assertEquals(8192, legacy.blockSize)
        assertFalse(legacy.canSend(8192, 0, audio = false))
        assertTrue(legacy.shouldReport(8192, 0, 100_000))
        assertFalse(legacy.acknowledges(8192, 0, 4096))
        assertTrue(legacy.acknowledges(8192, 0, 8192))
    }

    @Test fun radioStreamReadsAFullNegotiatedFrameAndRejectsOversizeOrWrongPath() {
        val frame = ByteArray(16_384 + 29) { it.toByte() }
        TransferWire.writeBlockHeader(frame, UUID.randomUUID(), 0, 16_384)
        assertArrayEquals(frame, frame.inputStream().readLanControlFrame(rfcomm = true))
        assertThrows(IOException::class.java) { frame.inputStream().readLanControlFrame() }
        ByteBuffer.wrap(frame).putInt(16_410)
        assertThrows(IOException::class.java) { frame.inputStream().readLanControlFrame(rfcomm = true) }
    }

    @Test fun singleBlockWriterPrioritizesControlsAndReleasesCanceledOrDisconnectedSenders() {
        val path = LanNotificationSession.Path(1, radio, Closeable {}, null)
        val control = byteArrayOf(1)
        try {
            for (mode in listOf("write", "cancel", "disconnect")) {
                val block = RfcommBlock(byteArrayOf(2, 3, 4))
                val task = FutureTask { path.writeBlock(block) }
                val worker = Thread(task).apply { start() }
                val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
                while (worker.state != Thread.State.WAITING && System.nanoTime() < deadline) Thread.yield()
                assertEquals(Thread.State.WAITING, worker.state)
                assertTrue(path.enqueue(control))
                assertSame(control, path.next()?.first)
                when (mode) {
                    "write" -> {
                        assertSame(block, path.next()?.second)
                        block.cancel()
                        assertFalse(block.finished)
                        block.complete(true)
                    }
                    "cancel" -> block.cancel()
                    else -> path.stop()
                }
                assertEquals(mode == "write", task.get(2, TimeUnit.SECONDS))
                assertArrayEquals(ByteArray(3), block.frame)
            }
        } finally { path.stop() }
    }

    @Test fun directPreferenceIsVolatileAndConflictNeedsLossOfTheOnlyWifi() {
        val preference = DirectPreference()
        val vpn = DirectEnvironment(8L, true, true, false)
        assertFalse(preference.skipP2p(vpn, 0))
        preference.remember(vpn, 0)
        assertTrue(preference.skipP2p(vpn, 899_999))
        assertFalse(preference.skipP2p(vpn, 900_000))
        preference.remember(vpn, 900_000)
        assertFalse(preference.skipP2p(vpn.copy(handle = 9L), 900_001))
        assertFalse(preference.skipP2p(vpn, 900_002))
        assertFalse(internetConflict(false, true, false, false, false))
        assertFalse(internetConflict(true, true, false, true, false))
        assertFalse(internetConflict(true, true, true, false, false))
        assertFalse(internetConflict(true, false, false, false, false))
        assertFalse(internetConflict(true, true, false, false, true))
        assertTrue(internetConflict(true, true, false, false, false))
    }

    @Test fun p2pProbeAndRetryShareOneInvitationAndRejectLateCallbacks() {
        assertEquals(2_500L, P2pJoinWindow.P2P_JOIN_MS)
        val trial = P2pJoinWindow(200, 120_200)
        assertEquals(1_200, trial.probeTimeout(200))
        assertEquals(400, trial.probeTimeout(200, vpnWithoutNetwork = true))
        assertEquals(50, trial.probeTimeout(2_650))
        assertEquals(0, trial.probeTimeout(2_700))
        assertFalse(trial.accept(2_700))
        val events = mutableListOf<String>()
        repeat(2) { trial.fallback({ events.add("cleanup") }, { events.add("specifier") }) }
        assertEquals(listOf("cleanup", "specifier"), events)
        assertFalse(trial.accept(3_000))
        val success = P2pJoinWindow(200, 300)
        assertEquals(100, success.probeTimeout(200))
        assertTrue(success.accept(299))
        success.fallback({ fail() }, { fail() })
    }

    @Test fun p2pGroupNameMatchingSupportsAndroid13RedactedSsidAndRejectsForeignGroups() {
        val target = "DIRECT-PB-0123456789ab"
        assertTrue(matchesDirectGroupName(target, target))
        assertTrue(matchesDirectGroupName("<unknown ssid>", target))
        assertTrue(matchesDirectGroupName("<UNKNOWN SSID>", target))
        assertTrue(matchesDirectGroupName("", target))
        assertTrue(matchesDirectGroupName("   ", target))
        assertTrue(matchesDirectGroupName(null, target))
        assertFalse(matchesDirectGroupName("DIRECT-PB-ffffffffffff", target))
        assertFalse(matchesDirectGroupName("ForeignWifiGroup", target))
    }

    @Test fun oneOutageDeadlineSpansP2pCleanupAndSpecifierBeforeHotspotCallback() {
        var now = 0L
        var conflicts = 0
        val timers = mutableMapOf<Runnable, Long>()
        val guard = DirectInternetGuard({ now }, { true },
            { task, delay -> timers[task] = now + delay }, { timers.remove(it) }, { conflicts++ })
        guard.check()
        val window = P2pJoinWindow(0, 120_000)
        now = window.deadline
        window.fallback({ now += 1_200 }, { guard.check() })
        assertEquals(10_000L, timers.values.single())
        now = 9_999
        guard.check(cellularReady = true)
        assertEquals(0, conflicts)
        assertEquals(10_000L, timers.values.single())
        val timer = timers.keys.single()
        now++
        timer.run()
        timer.run()
        guard.check()
        assertEquals(1, conflicts)
    }

    @Test fun vpnRecoveryCancelsOutageAndStaleCallbacksCannotFailAnotherInterval() {
        val original = DirectInternetRoute(false, true, cellular = true, vpn = true)
        val policy = DirectInternetPolicy(original, true)
        var current = original.copy(vpn = false)
        var now = 0L
        var conflicts = 0
        val timers = mutableMapOf<Runnable, Long>()
        val guard = DirectInternetGuard({ now }, { policy.interrupted(current, it) },
            { task, delay -> timers[task] = now + delay }, { timers.remove(it) }, { conflicts++ })
        guard.check()
        val old = timers.keys.single()
        now = 7_500
        guard.check()
        now = 9_999
        current = original
        guard.check(cellularReady = true)
        assertTrue(timers.isEmpty())
        now++
        current = original.copy(validated = false)
        guard.check()
        val next = timers.keys.single()
        old.run()
        assertEquals(20_000L, timers.values.single())
        guard.close()
        now = 20_000
        next.run()
        guard.check()
        assertTrue(timers.isEmpty())
        assertEquals(0, conflicts)
    }

    @Test fun p2pCredentialAndVpnGuardRemainMandatory() {
        assertEquals(10_000L, AndroidDirectPlatform.INTERNET_GRACE_MS)
        assertEquals(2_500L, AndroidDirectPlatform.CELLULAR_WAIT_MS)
        // WifiP2pConfig.Builder is an Android stub on the JVM. Lock down the production call explicitly.
        val repo = File(requireNotNull(System.getProperty("phonebridge.pairingVectors"))).toPath()
            .parent.parent.parent.parent.toFile()
        val source = repo.resolve("android/platform/src/main/kotlin/org/phonebridge/platform/AndroidDirectPlatform.kt").readText()
        val config = source.substringAfter("WifiP2pConfig.Builder()").substringBefore(".build()")
        assertTrue(config.contains(".enablePersistentMode(false)"))
        assertFalse(source.contains(".enablePersistentMode(true)"))
        assertTrue(source.contains("network.bindSocket(socket)"))
        assertTrue(source.contains("network::bindSocket"))
        assertTrue(source.contains("WIFI_MODE_FULL_LOW_LATENCY"))
        assertTrue(source.contains("networks.reserveDirectInterface"))
        assertTrue(source.contains("networks.releaseDirectInterface"))
        val vpn = DirectInternetRoute(false, true, cellular = true, vpn = true)
        val guard = DirectInternetPolicy(vpn, true)
        assertFalse(guard.interrupted(vpn, usingCellular = true))
        assertTrue(guard.interrupted(vpn.copy(vpn = false), usingCellular = true))
    }
}
