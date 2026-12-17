package org.phonebridge.platform

import com.phonebridge.feature.ui.contracts.UiErrorCode
import com.phonebridge.feature.ui.contracts.WifiDirectPhase
import com.phonebridge.feature.ui.contracts.WifiDirectState
import java.io.Closeable
import java.io.IOException
import java.io.InputStream
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketAddress
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import javax.net.ssl.SSLHandshakeException
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory
import org.junit.Assert.*
import org.junit.Test

class PhoneDirectTest {
    private val phone = LanHello("android", "windows", listOf("RFCOMM_SMALL_TRANSFER", "WIFI_DIRECT_BOOTSTRAP"))
    private val lan = LanHello("android", "windows", listOf("LAN_TRANSFER"))
    private val local = ipv4("192.0.2.22")
    private val go = InetSocketAddress(ipv4("192.0.2.1"), 42737)

    @Test
    fun policyKeepsLocalCapabilityIndependentAndRejectsOldPeers() = fixture { f ->
        assertTrue(f.latest.supported)
        assertEquals(UiErrorCode.LINK_UNAVAILABLE, f.direct.enable(true).errorCode)
        f.session.route = PhoneRoute(PhoneRoute.Kind.LAN, lan)
        assertTrue(f.direct.enable(true).accepted)
        assertEquals(0, f.platform.requests.size)
        f.session.route = PhoneRoute(PhoneRoute.Kind.RFCOMM, phone.copy(capabilities = listOf("RFCOMM_SMALL_TRANSFER")))
        f.direct.pathChanged(7, f.session.route!!.hello)
        assertEquals(UiErrorCode.UNSUPPORTED_FEATURE, f.direct.enable(true).errorCode)
        f.direct.request("LARGE_BATCH")
        f.direct.enable(false)
        f.awaitPhase(WifiDirectPhase.OFF)
        assertTrue(f.session.sent.isEmpty())
        f.platform.hardware = false
        assertEquals(UiErrorCode.DIRECT_NO_ADAPTER, f.direct.enable(true).errorCode)
        f.awaitPhase(WifiDirectPhase.FAILED)
        assertFalse(f.latest.supported)
        f.direct.enable(false)
        f.awaitPhase(WifiDirectPhase.OFF)
        println("Android coordinator policy: supported without RFCOMM, LAN starts=0, old-peer extension frames=0, offline and NO_ADAPTER distinguished")
    }

    @Test fun pickerIsSilentAndConfirmedWarmupIsShared() = fixture { f ->
        val caps = phone.copy(capabilities = phone.capabilities + "DIRECT_PREPARE_V1")
        f.session.route = PhoneRoute(PhoneRoute.Kind.RFCOMM, caps)
        f.direct.pathChanged(7, caps)
        val picker = f.direct.preparePicker()
        val id = f.pending()
        assertEquals(Frame(id, "DIRECT_REQUEST", "PREPARE"), f.session.sent.first())
        assertNull(f.platform.wifiPrompt)
        assertNull(f.direct.warmStart())
        picker.close()
        await { f.session.sent.size == 2 }
        assertEquals(Frame(id, "DIRECT_REQUEST", "RELEASE"), f.session.sent.last())
        f.clock = 40_000L
        repeat(3) { f.direct.warm() }
        await { f.session.sent.size == 3 }
        assertEquals(40_000L, f.direct.warmStart())
        f.clock += 2300
        assertEquals(4200L, PhoneTransfers.TurboRace(f.direct.warmStart()!!).remaining(f.clock))
        f.direct.requestTurbo {}
        f.direct.enable(false)
        f.awaitPhase(WifiDirectPhase.OFF)
        assertEquals(3, f.session.sent.count { it.type == "DIRECT_REQUEST" })
    }

    @Test
    fun reentrantPreparePickerMergesLeasesAndMicroBatchReleasesWithoutOffer() = fixture { f ->
        val caps = phone.copy(capabilities = phone.capabilities + "DIRECT_PREPARE_V1")
        f.session.route = PhoneRoute(PhoneRoute.Kind.RFCOMM, caps)
        f.direct.pathChanged(7, caps)

        // Two overlapping leases emit only one PREPARE and release only on last close.
        val first = f.direct.preparePicker()
        val id1 = f.pending()
        assertEquals(listOf(Frame(id1, "DIRECT_REQUEST", "PREPARE")), f.session.sent.toList())
        val second = f.direct.preparePicker()
        first.close()
        first.close()
        // Sync with worker queue by posting a dummy check via a third lease or awaiting state;
        // acquire + close third lease to flush FIFO queue and assert still no RELEASE while second is open.
        val third = f.direct.preparePicker()
        third.close()
        // Micro-batch (< 256 KiB) preflight decides not eligible for turbo/large, then closes second lease.
        val micro = PhoneTransferSource("tiny.bin", "application/octet-stream", 64 * 1024L, true, false, { error("unused") }, {})
        val (_, total) = PhoneTransfers.preflight(listOf(micro), bluetooth = true)
        assertEquals(64 * 1024L, total)
        assertFalse(PhoneTransfers.turboEligible(total, caps))
        assertEquals(1, f.session.sent.size)
        second.close()
        await { f.session.sent.size == 2 }
        assertEquals(Frame(id1, "DIRECT_REQUEST", "RELEASE"), f.session.sent.last())
        assertTrue(f.session.sent.none { it.value == "LARGE_BATCH" || it.value == "WARM_BATCH" })

        // Formal request takeover clears picker leases so subsequent lease close never sends RELEASE.
        val held = f.direct.preparePicker()
        await { f.session.sent.size == 3 }
        assertEquals("PREPARE", f.session.sent.last().value)
        f.direct.requestTurbo {}
        await { f.session.sent.size == 4 }
        assertEquals("LARGE_BATCH", f.session.sent.last().value)
        held.close()
        f.direct.onEnd(7, f.session.sent.last().id, "CLOSED")
        f.awaitPhase(WifiDirectPhase.OFF)
        assertEquals(1, f.session.sent.count { it.value == "RELEASE" })

        // Path loss clears active picker leases so closing afterward sends no stray RELEASE.
        val lostLease = f.direct.preparePicker()
        await { f.session.sent.size == 5 }
        f.direct.pathChanged(7, null)
        lostLease.close()
        f.direct.pathChanged(7, caps)
        val after = f.direct.preparePicker()
        await { f.session.sent.size == 6 }
        assertEquals("PREPARE", f.session.sent.last().value)
        after.close()
        await { f.session.sent.size == 7 }
        assertEquals("RELEASE", f.session.sent.last().value)
    }

    @Test
    fun pickerHandoffPreservesQueueOrderWhenWorkerIsBacklogged() {
        for (action in listOf("turbo", "large", "cancel", "lost")) fixture { f ->
            val caps = phone.copy(capabilities = phone.capabilities + "DIRECT_PREPARE_V1")
            f.session.route = PhoneRoute(PhoneRoute.Kind.RFCOMM, caps)
            f.direct.pathChanged(7, caps)
            val entered = CountDownLatch(1)
            val resume = CountDownLatch(1)
            f.session.onPrepare = {
                entered.countDown()
                check(resume.await(5, TimeUnit.SECONDS))
            }
            val picker = f.direct.preparePicker()
            try {
                assertTrue(entered.await(3, TimeUnit.SECONDS))
                val preflight = f.direct.preparePicker()
                picker.close()
                when (action) {
                    "turbo" -> f.direct.requestTurbo {}
                    "large" -> f.direct.request("LARGE_BATCH")
                    "lost" -> f.direct.pathChanged(7, null)
                }
                preflight.close()
                preflight.close()
                // Finish an admitted request normally before the FIFO barrier.
                // Simulating link loss here would start a five-second cooldown.
                f.direct.routeChanged(PhoneRoute(PhoneRoute.Kind.LAN, lan))
                f.direct.pathChanged(7, caps)
                f.direct.preparePicker().close()
            } finally {
                resume.countDown()
            }
            val expected = when (action) {
                "cancel" -> listOf("PREPARE", "RELEASE")
                "lost" -> listOf("PREPARE")
                else -> listOf("PREPARE", "LARGE_BATCH", "CLOSED")
            }
            await { f.session.sent.count { it.value == "PREPARE" } >= 2 && f.session.sent.last().value == "RELEASE" }
            assertEquals(action, expected + listOf("PREPARE", "RELEASE"), f.session.sent.map { it.value })
            assertEquals(f.session.sent[f.session.sent.lastIndex - 1].id, f.session.sent.last().id)
        }
    }

    @Test
    fun turboFallsBackQuietlyWhenUnavailableOrFailedAndHonorsCooldown() = fixture { f ->
        val resumes = AtomicInteger()
        f.rfcomm()
        f.platform.wifiEnabled = false
        f.direct.requestTurbo { resumes.incrementAndGet() }
        await { f.platform.wifiPrompt != null }
        f.platform.wifiPrompt!!(false)
        await { resumes.get() == 1 }
        assertTrue(f.session.sent.isEmpty())
        assertEquals(1, f.platform.promptsReleased.get())
        f.clock = 5_000
        f.platform.wifiEnabled = true
        f.direct.requestTurbo { resumes.incrementAndGet() }
        val id = f.pending()
        assertEquals(Frame(id, "DIRECT_REQUEST", "LARGE_BATCH"), f.session.sent.first())
        f.direct.onEnd(7, id, "JOIN_UNAVAILABLE")
        await { resumes.get() == 2 }
        f.awaitPhase(WifiDirectPhase.OFF)
        f.clock = 9_999
        f.direct.requestTurbo { resumes.incrementAndGet() }
        await { resumes.get() == 3 }
        assertEquals(1, f.session.sent.size)
        f.clock = 10_000
        f.direct.requestTurbo { resumes.incrementAndGet() }
        await { f.session.sent.size == 2 }
        f.direct.enable(false)
        await { resumes.get() == 4 }
        f.clock += 60_000
        f.direct.requestTurbo { resumes.incrementAndGet() }
        await { resumes.get() == 5 }
        assertEquals(2, f.session.sent.count { it.type == "DIRECT_REQUEST" })
        assertTrue(f.states.none { it.phase == WifiDirectPhase.FAILED })
    }

    @Test
    fun tieredCooldownsGiveZeroForClosedIdleFiveForTransientThirtyForPersistent() {
        assertEquals(0L, PhoneDirect.cooldownMs("CLOSED"))
        assertEquals(0L, PhoneDirect.cooldownMs("IDLE"))
        for (transient in listOf("JOIN_UNAVAILABLE", "EXPIRED", "LINK_LOST", "BUSY", "WIFI_OFF", "INTERNET_CONFLICT")) {
            assertEquals(5_000L, PhoneDirect.cooldownMs(transient))
        }
        for (persistent in listOf("PERMISSION_REQUIRED", "NO_ADAPTER", "LEGACY_UNSUPPORTED", "AUTH_FAILED")) {
            assertEquals(30_000L, PhoneDirect.cooldownMs(persistent))
        }

        // Silent CLOSED and IDLE must impose zero cooldown.
        for (normal in listOf("CLOSED", "IDLE")) fixture { f ->
            val resumes = AtomicInteger()
            f.rfcomm()
            f.clock = 10_000
            f.direct.requestTurbo { resumes.incrementAndGet() }
            val first = f.pending()
            f.direct.onEnd(7, first, normal)
            await { resumes.get() == 1 }
            f.awaitPhase(WifiDirectPhase.OFF)
            f.direct.requestTurbo { resumes.incrementAndGet() }
            await { f.session.sent.size == 2 }
            assertNotEquals(first, f.session.sent.last().id)
        }

        // Transient failure cools down 5,000 ms; persistent failure cools down 30,000 ms.
        for ((code, expectedWait) in listOf("INTERNET_CONFLICT" to 5_000L, "AUTH_FAILED" to 30_000L)) fixture { f ->
            val resumes = AtomicInteger()
            f.rfcomm()
            f.clock = 10_000
            f.direct.requestTurbo { resumes.incrementAndGet() }
            val first = f.pending()
            f.direct.onOffer(7, invitation(first))
            await { f.platform.requests.size == 1 }
            f.platform.failed!!(code)
            await { resumes.get() == 1 }
            f.awaitPhase(WifiDirectPhase.OFF)
            f.clock = 10_000 + expectedWait - 1
            f.direct.requestTurbo { resumes.incrementAndGet() }
            await { resumes.get() == 2 }
            assertEquals(1, f.session.sent.count { it.type == "DIRECT_REQUEST" })
            f.clock = 10_000 + expectedWait
            f.direct.requestTurbo { resumes.incrementAndGet() }
            await { f.session.sent.count { it.type == "DIRECT_REQUEST" } == 2 }
        }
    }

    @Test
    fun fourTriggersHaveOneRequestAndUnknownPreflightStopsAtLimitPlusOne() {
        val limit = PhoneTransfers.SMALL_LIMIT
        var observed = 0L
        val unknown = PhoneTransferSource("synthetic.bin", "application/octet-stream", null, false, false, {
            object : InputStream() {
                override fun read() = error("fixture requires bounded reads")
                override fun read(bytes: ByteArray, offset: Int, count: Int): Int {
                    observed += count
                    check(observed <= limit + 1)
                    return count
                }
            }
        }, {})
        val known = PhoneTransferSource("known.bin", "application/octet-stream", limit + 1, true, false,
            { error("known oversize source must not be opened") }, {})
        listOf("known", "unknown", "paused", "manual").forEach { trigger -> fixture { f ->
            f.rfcomm()
            when (trigger) {
                "known" -> { assertEquals(limit + 1, PhoneTransfers.preflight(listOf(known), true).second); f.direct.request("LARGE_BATCH") }
                "unknown" -> { assertNull(PhoneTransfers.preflight(listOf(unknown), true).second); f.direct.request("LARGE_BATCH") }
                "paused" -> f.direct.request("PAUSED_BATCH")
                else -> assertTrue(f.direct.enable(true).accepted)
            }
            val id = f.pending()
            f.direct.onOffer(7, invitation(id))
            f.direct.onOffer(7, invitation(id))
            await { f.platform.requests.size == 1 }
            f.direct.enable(false)
            f.awaitPhase(WifiDirectPhase.OFF)
            assertEquals(1, f.platform.requests.size)
            assertEquals(1, f.platform.released.get())
            assertEquals(1, f.session.sent.count { it.type == "DIRECT_REQUEST" })
            assertTrue(f.direct.enable(false).accepted)
            val late = f.network()
            f.platform.ready!!(late)
            await { late.closed.get() }
            assertEquals(WifiDirectPhase.OFF, f.latest.phase)
            println("Android coordinator trigger=$trigger requests=1 duplicate ignored close idempotent late network released")
        } }
        assertEquals(limit + 1, observed)
        println("Android Bluetooth preflight stopped at $observed bytes")
    }

    @Test
    fun manualDisconnectReleasesDirectJoinAndReconnectedBluetoothCanRequestAgain() = fixture { f ->
        f.rfcomm()
        f.direct.request("PAUSED_BATCH")
        val original = f.pending()
        f.direct.onOffer(7, invitation(original))
        await { f.platform.requests.size == 1 && f.platform.ready != null }
        val oldReady = checkNotNull(f.platform.ready)

        f.session.route = null
        f.direct.disconnect()
        f.awaitPhase(WifiDirectPhase.OFF)
        assertEquals(1, f.platform.released.get())
        val staleNetwork = f.network()
        oldReady(staleNetwork)
        await { staleNetwork.closed.get() }
        assertTrue(staleNetwork.events.isEmpty())

        f.rfcomm()
        f.direct.request("PAUSED_BATCH")
        await { f.session.sent.count { it.type == "DIRECT_REQUEST" } == 2 }
        assertNotEquals(original, f.session.sent.last().id)
    }

    @Test
    fun wifiOffResumesTheOriginalInvitationFromEitherSide() {
        for (startedOnPhone in listOf(true, false)) fixture { f ->
            f.rfcomm()
            f.platform.wifiEnabled = false
            val id = if (startedOnPhone) {
                assertTrue(f.direct.enable(true).accepted)
                f.pending()
            } else "windows-invitation"
            val offer = invitation(id)
            f.direct.onOffer(7, offer)
            f.awaitPhase(WifiDirectPhase.JOINING)
            await { f.platform.wifiPrompt != null }
            assertTrue(f.platform.requests.isEmpty())

            f.platform.wifiEnabled = true
            val result = checkNotNull(f.platform.wifiPrompt)
            result(true)
            result(true)
            f.session.acceptLan = true
            await { f.platform.requests.size == 1 }
            assertEquals(listOf(id), f.platform.requests.toList())
            assertEquals(1, f.platform.promptsReleased.get())
            f.platform.ready!!(f.network())
            f.awaitPhase(WifiDirectPhase.READY)
            assertEquals(0, f.platform.released.get())
            assertEquals(if (startedOnPhone) 1 else 0, f.session.sent.count { it.type == "DIRECT_REQUEST" })
        }
    }

    @Test
    fun declineCancelAndExpiryReleaseWifiPromptAndIgnoreLateApproval() {
        for ((code, error) in listOf(
            "JOIN_DECLINED" to UiErrorCode.DIRECT_JOIN_DECLINED,
            "CLOSED" to UiErrorCode.NONE,
            "EXPIRED" to UiErrorCode.DIRECT_EXPIRED,
        )) fixture { f ->
            f.rfcomm()
            f.platform.wifiEnabled = false
            val id = "windows-invitation"
            f.direct.onOffer(7, invitation(id))
            await { f.platform.wifiPrompt != null }
            val result = checkNotNull(f.platform.wifiPrompt)
            when (code) {
                "JOIN_DECLINED" -> result(false)
                "CLOSED" -> f.direct.enable(false)
                "EXPIRED" -> { f.clock = 120_000; f.direct.checkExpiry() }
            }
            f.awaitPhase(if (code == "CLOSED") WifiDirectPhase.OFF else WifiDirectPhase.FAILED)
            assertEquals(error, f.latest.errorCode)
            assertEquals(1, f.platform.promptsReleased.get())
            assertEquals(listOf(Frame(id, "DIRECT_END", code)), f.session.sent.toList())

            f.platform.wifiEnabled = true
            result(true)
            f.direct.enable(true)
            f.awaitPhase(WifiDirectPhase.NEGOTIATING)
            assertTrue(f.platform.requests.isEmpty())
        }
    }

    @Test fun authenticatedGroupFrequencyIsPrivateShortLivedAndConsumedOnce() {
        val cache = DirectChannelPreference()
        assertEquals(null, cache.take(10))
        cache.remember(2412, 10)
        assertEquals(null, cache.take(11))
        cache.remember(5805, 20)
        assertEquals(5805, cache.take(21))
        assertEquals(null, cache.take(22))
        cache.remember(5200, 30)
        assertEquals(null, cache.take(900_030))
    }

    @Test fun turboWifiEnableAndRadioReconnectKeepOneAuthenticatedStream() = fixture { f ->
        f.rfcomm()
        f.platform.wifiEnabled = false
        val resumed = AtomicInteger()
        f.direct.requestTurbo { resumed.incrementAndGet() }
        await { f.platform.wifiPrompt != null }
        f.platform.wifiEnabled = true
        f.platform.wifiPrompt!!(true)
        val id = f.pending()
        f.direct.onOffer(7, invitation(id))
        await { f.platform.ready != null }
        f.session.acceptLan = true
        val network = f.network()
        f.platform.ready!!(network)
        f.awaitPhase(WifiDirectPhase.READY)
        f.direct.pathChanged(7, null)
        f.direct.pathChanged(8, phone)
        f.direct.pathChanged(7, null)
        f.direct.onEnd(7, id, "LINK_LOST")
        f.direct.onEnd(8, id, "CLOSED")
        f.direct.requestTurbo { resumed.incrementAndGet() }
        await { resumed.get() > 0 }
        assertEquals(1, resumed.get())
        assertEquals(WifiDirectPhase.READY, f.latest.phase)
        assertFalse(network.closed.get())
        f.direct.routeChanged(null)
        await { network.closed.get() }
        assertEquals(1, f.platform.released.get())
    }

    @Test
    fun validatedCellularAllowsAHotspotOnSingleWifiWhilePreservingInternet() {
        val wifi = DirectInternetRoute(wifi = true, validated = true)
        val mobile = DirectInternetRoute(wifi = false, validated = true, cellular = true)
        val offline = DirectInternetRoute(wifi = false, validated = false)

        val singleWifi = DirectInternetPolicy(wifi, supportsConcurrentWifi = false)
        assertFalse(singleWifi.canJoin(cellularReady = false))
        assertTrue(singleWifi.canJoin(cellularReady = true))
        assertFalse(singleWifi.interrupted(mobile, usingCellular = true))
        assertTrue(singleWifi.interrupted(offline, usingCellular = true))

        val concurrent = DirectInternetPolicy(wifi, supportsConcurrentWifi = true)
        assertTrue(concurrent.canJoin(cellularReady = false))
        assertFalse(concurrent.interrupted(wifi, usingCellular = false))
        assertTrue(concurrent.interrupted(mobile, usingCellular = false))

        val localPlusMobile = DirectInternetPolicy(mobile, supportsConcurrentWifi = false)
        assertFalse(localPlusMobile.canJoin(cellularReady = false))
        assertTrue(localPlusMobile.canJoin(cellularReady = true))
        assertFalse(localPlusMobile.interrupted(mobile, usingCellular = true))
        assertTrue(localPlusMobile.interrupted(offline, usingCellular = true))
        val offlineOnly = DirectInternetPolicy(offline, supportsConcurrentWifi = false)
        assertTrue(offlineOnly.canJoin(cellularReady = false))
        assertFalse(offlineOnly.interrupted(offline, usingCellular = false))
        assertTrue(offlineOnly.interrupted(offline, usingCellular = true))
    }

    @Test
    fun internetConflictRejectsTheInviteOrReleasesTheDirectLink() {
        for (joined in listOf(false, true)) fixture { f ->
            f.rfcomm()
            val id = "windows-invitation"
            if (!joined) f.platform.requestFailure = "INTERNET_CONFLICT"
            f.direct.onOffer(7, invitation(id))
            if (joined) {
                await { f.platform.requests.size == 1 }
                f.session.acceptLan = true
                val network = f.network()
                f.platform.ready!!(network)
                f.awaitPhase(WifiDirectPhase.READY)
                f.platform.failed!!("INTERNET_CONFLICT")
                f.awaitPhase(WifiDirectPhase.FAILED)
                assertTrue(network.closed.get())
                assertEquals(1, f.platform.released.get())
            } else {
                f.awaitPhase(WifiDirectPhase.FAILED)
                assertTrue(f.platform.requests.isEmpty())
            }
            assertEquals(UiErrorCode.DIRECT_INTERNET_CONFLICT, f.latest.errorCode)
            assertEquals(listOf(Frame(id, "DIRECT_END", "JOIN_UNAVAILABLE")), f.session.sent.toList())
            assertEquals(PhoneRoute.Kind.RFCOMM, f.session.route?.kind)
        }
    }

    @Test
    fun rejectsPhysicalAssociationUntilAuthenticationAndReportsFailures() {
        for (mode in listOf("pin", "capability", "ready")) fixture { f ->
            f.rfcomm()
            f.direct.enable(true)
            f.direct.onOffer(7, invitation(f.pending()))
            await { f.platform.requests.size == 1 }
            f.session.acceptLan = mode == "ready"
            val network = f.network(badPin = mode == "pin")
            f.platform.ready!!(network)
            f.awaitPhase(if (mode == "ready") WifiDirectPhase.READY else WifiDirectPhase.FAILED)
            assertTrue(f.states.any { it.phase == WifiDirectPhase.AUTHENTICATING })
            if (mode != "ready") {
                assertTrue(f.states.none { it.phase == WifiDirectPhase.READY })
                assertEquals(UiErrorCode.SESSION_MISMATCH, f.latest.errorCode)
            } else {
                await { network.events.size == 6 }
                assertEquals(listOf("bind", "connect", "verify", "bind", "connect", "verify"), network.events.toList())
                f.platform.failed!!("LINK_LOST")
                f.awaitPhase(WifiDirectPhase.FAILED)
                await { network.closed.get() }
                assertThrows(IOException::class.java) { network.dial(go) }
                assertEquals(6, network.events.size)
            }
            assertTrue(f.latest.supported)
            println("Android coordinator auth=$mode READY=${mode == "ready"} orderedSocketEvents=${network.events.size} fallbackDials=0")
        }
        for ((code, expected) in listOf(
            "NO_ADAPTER" to UiErrorCode.DIRECT_NO_ADAPTER, "WIFI_OFF" to UiErrorCode.DIRECT_WIFI_OFF,
            "LEGACY_UNSUPPORTED" to UiErrorCode.DIRECT_LEGACY_UNSUPPORTED, "BUSY" to UiErrorCode.DIRECT_BUSY,
            "EXPIRED" to UiErrorCode.DIRECT_EXPIRED, "JOIN_DECLINED" to UiErrorCode.DIRECT_JOIN_DECLINED,
            "JOIN_UNAVAILABLE" to UiErrorCode.DIRECT_JOIN_UNAVAILABLE, "PERMISSION_REQUIRED" to UiErrorCode.PERMISSION_REQUIRED,
        )) fixture { f ->
            f.rfcomm(); f.direct.enable(true)
            val id = f.pending()
            f.direct.onOffer(7, invitation(id))
            await { f.platform.requests.size == 1 }
            f.direct.onEnd(7, "another-id", code)
            if (code == "EXPIRED") { f.clock = 120_000; f.direct.checkExpiry() }
            else if (code == "JOIN_DECLINED") f.direct.onEnd(7, id, code)
            else f.platform.failed!!(code)
            f.awaitPhase(WifiDirectPhase.FAILED)
            assertEquals(expected, f.latest.errorCode)
            assertEquals(PhoneRoute.Kind.RFCOMM, f.session.route!!.kind)
            assertEquals(1, f.platform.released.get())
            println("Android coordinator platform=$code ui=$expected route=RFCOMM")
        }
    }

    @Test
    fun boundSocketRejectsOffPrefixAndWrongLocalInterface() {
        val offPrefix = InetSocketAddress(ipv4("198.51.100.1"), go.port)
        val network = Network()
        assertThrows(IOException::class.java) { network.dial(offPrefix) }
        assertTrue(network.events.isEmpty())
        assertThrows(IOException::class.java) { Network(actualLocal = ipv4("198.51.100.22")).dial(go) }
        network.close()
        assertThrows(IOException::class.java) { network.dial(go) }
    }

    private inner class Fixture : Closeable {
        @Volatile var clock = 0L
        val platform = Platform()
        val session = Session()
        val states = CopyOnWriteArrayList<WifiDirectState>()
        val completed = CountDownLatch(1)
        val direct = PhoneDirect(platform, session, { state ->
            check(state.supported || state.phase in listOf(WifiDirectPhase.OFF, WifiDirectPhase.FAILED))
            states += state
            if (state.phase == WifiDirectPhase.FAILED || state.phase == WifiDirectPhase.OFF && states.size > 1) completed.countDown()
        }, { clock })
        val latest get() = states.last()
        init {
            session.ready = { direct.routeChanged(PhoneRoute(PhoneRoute.Kind.DIRECT, lan)) }
            session.completed = completed
        }
        fun rfcomm() { session.route = PhoneRoute(PhoneRoute.Kind.RFCOMM, phone); direct.pathChanged(7, phone) }
        fun pending(): String { await { session.sent.any { it.type == "DIRECT_REQUEST" } }; return session.sent.first().id }
        fun awaitPhase(phase: WifiDirectPhase) = await { latest.phase == phase }
        fun network(badPin: Boolean = false) = Network(badPin)
        override fun close() { completed.countDown(); direct.close() }
    }

    private inner class Network(private val badPin: Boolean = false, private val actualLocal: Inet4Address = local) : PhoneDirectNetwork {
        val closed = AtomicBoolean()
        val events = CopyOnWriteArrayList<String>()
        override val endpoints = listOf(go)
        private val bound = DirectSocketBinding({ DirectLinkProperties(listOf(local), listOf(DirectPrefix(go.address as Inet4Address, 24))) }, { socket ->
            check(!socket.isConnected); events += "bind"
        })
        override fun dial(endpoint: InetSocketAddress): SSLSocket {
            if (closed.get()) throw IOException("network closed")
            val socket = object : Socket() {
                private var peer: SocketAddress? = null
                override fun connect(endpoint: SocketAddress, timeout: Int) { events += "connect"; peer = endpoint }
                override fun getRemoteSocketAddress() = peer
                override fun getLocalAddress(): InetAddress { events += "verify"; return actualLocal }
            }
            bound.connect(socket, endpoint, 3000)
            if (badPin) throw SSLHandshakeException("fixture pin mismatch")
            return SSLSocketFactory.getDefault().createSocket() as SSLSocket
        }
        override fun close() { if (closed.compareAndSet(false, true)) bound.close() }
    }

    private class Platform : PhoneDirectPlatform {
        @Volatile var hardware = true
        @Volatile var wifiEnabled = true
        @Volatile var wifiPrompt: ((Boolean) -> Unit)? = null
        @Volatile var requestFailure: String? = null
        override val supported get() = hardware
        val requests = CopyOnWriteArrayList<String>()
        val released = AtomicInteger()
        val promptsReleased = AtomicInteger()
        @Volatile var ready: ((PhoneDirectNetwork) -> Unit)? = null
        @Volatile var failed: ((String) -> Unit)? = null
        override fun hasPermission() = true
        override fun isWifiEnabled() = wifiEnabled
        override fun requestWifiEnable(quiet: Boolean, result: (Boolean) -> Unit): Closeable {
            wifiPrompt = result
            return Closeable { promptsReleased.incrementAndGet() }
        }
        override fun request(invitation: DirectInvitation, ready: (PhoneDirectNetwork) -> Unit, failed: (String) -> Unit): Closeable {
            requestFailure?.let { throw DirectPlatformFailure(it) }
            this.ready = ready; this.failed = failed
            requests += invitation.id
            return Closeable { released.incrementAndGet() }
        }
    }

    private data class Frame(val id: String, val type: String, val value: String)
    private class Session : PhoneDirectControl {
        var onPrepare: (() -> Unit)? = null
        @Volatile var route: PhoneRoute? = null
        val sent = CopyOnWriteArrayList<Frame>()
        var acceptLan = false
        lateinit var ready: () -> Unit
        lateinit var completed: CountDownLatch
        override fun directRoute() = route
        override fun sendDirect(path: Long, hello: LanHello, id: String, type: String, field: String, value: String): Int {
            assertEquals(7L, path)
            sent += Frame(id, type, value)
            if (value == "PREPARE") onPrepare?.invoke()
            return 0
        }
        override fun runDirect(socket: SSLSocket, authorize: () -> Boolean, dial: (Int) -> SSLSocket): Boolean {
            if (!authorize() || !acceptLan) return false
            ready()
            dial(42737).close()
            completed.await(3, TimeUnit.SECONDS)
            return true
        }
    }

    private fun invitation(id: String) = DirectInvitation(id, "synthetic", "synthetic", listOf(go))
    private fun fixture(action: (Fixture) -> Unit) = Fixture().use(action)
    private fun ipv4(text: String) = InetAddress.getByName(text) as Inet4Address
    private fun await(predicate: () -> Boolean) {
        val start = System.nanoTime()
        while (!predicate()) {
            check(System.nanoTime() - start < TimeUnit.SECONDS.toNanos(4)) { "coordinator fixture timed out" }
            Thread.sleep(5)
        }
    }
}
