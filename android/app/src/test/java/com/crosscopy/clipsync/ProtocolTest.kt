package com.crosscopy.clipsync

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.BufferedOutputStream
import java.io.DataInputStream
import java.net.InetAddress
import java.net.ServerSocket
import java.util.Base64

class ProtocolTest {

    @Test
    fun sealOpenRoundTrip() {
        val key = ByteArray(32) { it.toByte() }
        val body = Protocol.seal(key, Protocol.TYPE_TEXT, 42, "ciao".toByteArray())
        val msg = Protocol.open(key, body)
        assertEquals(Protocol.TYPE_TEXT, msg.type)
        assertEquals(42L, msg.id)
        assertEquals("ciao", String(msg.payload))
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
                val hello = Protocol.open(key, Protocol.readFrame(inp))
                assertEquals(Protocol.TYPE_HELLO, hello.type)
                Protocol.writeFrame(out, Protocol.seal(key, Protocol.TYPE_HELLO, 0, Protocol.HELLO))
                Protocol.writeFrame(out, Protocol.seal(key, Protocol.TYPE_INFO, 0, "18765|".toByteArray()))
                val latest = Protocol.open(key, Protocol.readFrame(inp))
                println("latest clip type=${latest.type} text=${String(latest.payload)}")
                assertEquals(Protocol.TYPE_TEXT, latest.type)
                assertTrue(String(latest.payload).startsWith("test uscita"))
            }
        }
    }
}
