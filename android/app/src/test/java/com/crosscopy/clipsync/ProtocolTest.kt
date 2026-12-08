package com.crosscopy.clipsync

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.BufferedOutputStream
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.IOException
import java.net.InetAddress
import java.net.ServerSocket
import java.util.Base64

class ProtocolTest {

    private val key = ByteArray(32) { it.toByte() }

    @Test
    fun sealOpenRoundTrip() {
        val body = Protocol.seal(key, Protocol.TYPE_TEXT, 42, "ciao".toByteArray())
        val msg = Protocol.open(key, body)
        assertEquals(Protocol.TYPE_TEXT, msg.type)
        assertEquals(42L, msg.id)
        assertEquals("ciao", String(msg.payload))
    }

    @Test(expected = Exception::class)
    fun wrongKeyIsRejected() {
        val body = Protocol.seal(key, Protocol.TYPE_TEXT, 1, "x".toByteArray())
        Protocol.open(ByteArray(32), body)
    }

    @Test(expected = Exception::class)
    fun tamperedFrameIsRejected() {
        val body = Protocol.seal(key, Protocol.TYPE_TEXT, 1, "x".toByteArray())
        body[body.size - 1] = (body[body.size - 1] + 1).toByte()
        Protocol.open(key, body)
    }

    @Test
    fun replayedHelloFailsWithNewNonces() {
        val nI = Protocol.newNonce()
        val oldSk = Protocol.sessionKey(key, nI, Protocol.newNonce())
        val recordedHello = Protocol.seal(oldSk, Protocol.TYPE_HELLO, 0, Protocol.helloPayload(true))
        val newSk = Protocol.sessionKey(key, nI, Protocol.newNonce()) // responder picked a fresh nonce
        val rejected = try { Protocol.checkHello(newSk, recordedHello, fromInitiator = true); false } catch (e: Exception) { true }
        assertTrue(rejected)
    }

    @Test
    fun reflectedHelloIsRejected() {
        val sk = Protocol.sessionKey(key, Protocol.newNonce(), Protocol.newNonce())
        val mine = Protocol.seal(sk, Protocol.TYPE_HELLO, 0, Protocol.helloPayload(true))
        val rejected = try { Protocol.checkHello(sk, mine, fromInitiator = false); false } catch (e: Exception) { true }
        assertTrue(rejected)
    }

    @Test
    fun oversizedHandshakeFrameIsRejected() {
        val out = ByteArrayOutputStream()
        Protocol.writeFrame(out, ByteArray(Protocol.MAX_HANDSHAKE_FRAME + 1))
        val ok = try { Protocol.readFrame(DataInputStream(ByteArrayInputStream(out.toByteArray())), Protocol.MAX_HANDSHAKE_FRAME); true } catch (e: IOException) { false }
        assertFalse(ok)
    }

    /**
     * Acts as the phone: listens on 127.0.0.1:18765 and waits for the real PC app to connect out.
     * Needs ClipSync running with "127.0.0.1:18765" in %APPDATA%\ClipSync\phones.txt.
     */
    @Test
    fun realPcAppConnectsToPhone() {
        val keyB64 = System.getenv("CLIPSYNC_KEY").orEmpty()
        assumeTrue(keyB64.isNotEmpty())
        val key = Base64.getDecoder().decode(keyB64)
        assertArrayEquals(key, Protocol.decodeCode(System.getenv("CLIPSYNC_CODE")!!))

        ServerSocket(18765, 5, InetAddress.getByName("127.0.0.1")).use { ss ->
            ss.soTimeout = 40_000
            ss.accept().use { s ->
                s.soTimeout = 5000
                val inp = DataInputStream(s.getInputStream())
                val out = BufferedOutputStream(s.getOutputStream())
                assertEquals(Protocol.MODE_CONNECT, inp.read())
                val nI = Protocol.readFrame(inp, Protocol.MAX_HANDSHAKE_FRAME)
                val nR = Protocol.newNonce()
                Protocol.writeFrame(out, nR)
                val sk = Protocol.sessionKey(key, nI, nR)
                Protocol.checkHello(sk, Protocol.readFrame(inp, Protocol.MAX_HANDSHAKE_FRAME), fromInitiator = true)
                Protocol.writeFrame(out, Protocol.seal(sk, Protocol.TYPE_HELLO, 0, Protocol.helloPayload(false)))
                Protocol.writeFrame(out, Protocol.seal(sk, Protocol.TYPE_INFO, 0, "18765|".toByteArray()))
                val latest = Protocol.open(sk, Protocol.readFrame(inp))
                println("latest clip type=${latest.type} text=${String(latest.payload)}")
                assertEquals(Protocol.TYPE_TEXT, latest.type)
                assertTrue(String(latest.payload).startsWith("test v2"))
            }
        }
    }
}
