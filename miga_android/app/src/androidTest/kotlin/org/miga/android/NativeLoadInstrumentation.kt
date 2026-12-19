package org.miga.android

import android.app.Activity
import android.app.Instrumentation
import android.os.Bundle
import android.content.Intent
import hev.htproxy.TProxyService
import org.junit.runner.JUnitCore
import org.junit.runner.Description
import org.junit.runner.Request
import org.junit.runner.notification.RunListener
import org.miga.core.LocalDirectSocksTest
import org.miga.core.LocalDirectSocksIdleTest
import org.miga.core.LocalDirectSocksStallTest

/** Confirms that Android can load the packaged library and register its JNI methods. */
class NativeLoadInstrumentation : Instrumentation() {
    private var suite = "native"
    private var selectedTest: String? = null

    override fun onCreate(arguments: Bundle?) {
        suite = arguments?.getString("suite") ?: "native"
        selectedTest = arguments?.getString("test")
        super.onCreate(arguments)
        start()
    }

    // Generate only in-memory packets. Do not open a socket or start a VPN.
    private fun verifyMirrorLink() {
        val api = ProtocolV2Native
        val target = 0x08080808
        check(api.mirrorCreate(0x7f000001, 12345) == 0L)
        val id = api.mirrorCreate(target, 12345)
        check(id != 0L)
        try {
            check(!api.mirrorReady(id))
            val body = byteArrayOf(7, 8, 9)
            check(!api.mirrorSend(id, 12345, body))
            val probe = checkNotNull(api.mirrorPoll(id, 0))
            check(probe.size == 56 && probe[33].toInt() == 1)
            check(api.mirrorProbe(id))
            check(probe.contentEquals(api.mirrorPoll(id, 0)))
            val ack = probe.copyOf()
            probe.copyInto(ack, 16, 12, 16)
            probe.copyInto(ack, 12, 16, 20)
            probe.copyInto(ack, 22, 20, 22)
            probe.copyInto(ack, 20, 22, 24)
            ack[33] = 3
            val invalid = ack.copyOf()
            invalid[40] = invalid[40].inc()
            check(!api.mirrorAccept(id, invalid))
            check(api.mirrorAccept(id, ack) && api.mirrorReady(id))
            check(api.mirrorSend(id, 12345, body))
            val wire = checkNotNull(api.mirrorPoll(id, 0))
            check(wire.copyOfRange(40, wire.size).contentEquals(body))
            val response = java.nio.ByteBuffer.allocate(28 + body.size)
            response.put(ack, 0, 28).put(body)
            response.putShort(2, response.capacity().toShort()).putInt(12, target)
            response.putShort(20, 12345).putShort(22, 30002).putShort(24, (8 + body.size).toShort())
            check(api.mirrorAccept(id, response.array()))
            check(byteArrayOf(0x30, 0x39, 7, 8, 9).contentEquals(api.mirrorReceive(id, 0)))
        } finally {
            api.mirrorClose(id)
        }
        check(!api.mirrorReady(id) && api.mirrorPoll(id, 0) == null)
    }

    override fun onStart() {
        super.onStart()
        val result = Bundle()
        try {
            if (suite == "route-echo") {
                check(targetContext.packageName == "org.miga.android.devicechecks")
                val destination = java.net.InetAddress.getByName("192.88.99.0")
                val payload = "MIGA-QA1".toByteArray()
                val until = android.os.SystemClock.elapsedRealtime() + 40000
                var passed = false
                java.net.DatagramSocket().use { socket ->
                    socket.connect(destination, 17777)
                    check(socket.localAddress.hostAddress == "10.254.83.2") { "Peer application has no MIGA route" }
                    socket.soTimeout = 750
                    while (!passed && android.os.SystemClock.elapsedRealtime() < until) {
                        socket.send(java.net.DatagramPacket(payload, payload.size))
                        val answer = java.net.DatagramPacket(ByteArray(64), 64)
                        try { socket.receive(answer) } catch (_: java.net.SocketTimeoutException) { continue }
                        passed = answer.data.copyOf(answer.length).contentEquals(payload)
                    }
                }
                result.putString("route-echo", if (passed) "passed" else "timeout")
                finish(if (passed) Activity.RESULT_OK else Activity.RESULT_CANCELED, result)
                return
            }
            if (targetContext.packageName == "org.miga.android.devicechecks") {
                startActivitySync(Intent().setClassName(targetContext.packageName,
                    "org.miga.android.devicechecks.CheckActivity").addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
            }
            require(suite == "native" || suite == "direct") { "Unknown test suite" }
            if (suite == "direct") {
                val runnerThread = Thread.currentThread()
                val watchdog = Thread({
                    try {
                        Thread.sleep(90_000)
                        val timeout = Bundle()
                        timeout.putString("timeout", "DIRECT suite exceeded 90 seconds")
                        sendStatus(-1, timeout)
                        timeout.putString("runnerStack", runnerThread.stackTrace.joinToString("\n"))
                        finish(Activity.RESULT_CANCELED, timeout)
                    } catch (_: InterruptedException) { }
                }, "device-check-watchdog").apply { isDaemon = true; start() }
                val runner = JUnitCore()
                runner.addListener(object : RunListener() {
                    override fun testStarted(description: Description) {
                        sendStatus(1, Bundle().apply { putString("test", description.displayName) })
                    }
                    override fun testFinished(description: Description) {
                        sendStatus(0, Bundle().apply { putString("finished", description.displayName) })
                    }
                })
                val tests = try {
                    val classes = listOf(LocalDirectSocksTest::class.java,
                        LocalDirectSocksIdleTest::class.java, LocalDirectSocksStallTest::class.java)
                    val requested = selectedTest
                    if (requested == null) runner.run(*classes.toTypedArray()) else {
                        val parts = requested.split("#", limit = 2)
                        require(parts.size == 2) { "Expected Class#method" }
                        val type = classes.single { it.simpleName == parts[0] }
                        runner.run(Request.method(type, parts[1]))
                    }
                } finally { watchdog.interrupt() }
                result.putInt("tests", tests.runCount)
                result.putInt("failures", tests.failureCount)
                result.putInt("ignored", tests.ignoreCount)
                result.putLong("elapsedMillis", tests.runTime)
                result.putString("details", tests.failures.joinToString("\n") { "${it.testHeader}: ${it.trace}" })
                finish(if (tests.wasSuccessful()) Activity.RESULT_OK else Activity.RESULT_CANCELED, result)
                return
            }
            TProxyService.TProxyIsRunning()
            check(ProtocolV2Native.port(0L) == 0)
            verifyMirrorLink()
            result.putString("mirrorLink", "ok")
            result.putString("nativeLoad", "ok")
            finish(Activity.RESULT_OK, result)
        } catch (failure: Throwable) {
            result.putString("nativeLoad", failure.javaClass.simpleName)
            finish(Activity.RESULT_CANCELED, result)
        }
    }
}
