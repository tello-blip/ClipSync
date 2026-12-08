package com.crosscopy.clipsync

import java.io.DataInputStream
import java.io.IOException
import java.io.OutputStream
import java.nio.ByteBuffer
import java.security.SecureRandom
import java.util.UUID
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * Same wire format as the PC (pc/ClipSync/Protocol.cs):
 *   connection start: 1 byte mode ('C' encrypted session, 'P' Bluetooth pairing)
 *   frame: [uint32 BE length][body]
 *   encrypted body: [nonce 12][ciphertext + tag 16]   AES-256-GCM
 *   plaintext: [type 1][id int64 BE][payload]
 */
object Protocol {
    const val TCP_PORT = 8765
    val SERVICE_UUID: UUID = UUID.fromString("6f1c2b9e-4d3a-4f8e-9a51-c3d2e7b8a041")
    private const val MAX_FRAME = 32 * 1024 * 1024

    const val MODE_CONNECT = 'C'.code
    const val MODE_PAIR = 'P'.code

    const val TYPE_TEXT = 1
    const val TYPE_PNG = 2
    const val TYPE_HELLO = 16
    const val TYPE_INFO = 17
    const val TYPE_PING = 18

    val HELLO = "CLIPSYNC1".toByteArray(Charsets.US_ASCII)

    private val random = SecureRandom()

    class Message(val type: Int, val id: Long, val payload: ByteArray)

    fun writeFrame(out: OutputStream, body: ByteArray) = synchronized(out) {
        out.write(ByteBuffer.allocate(4).putInt(body.size).array())
        out.write(body)
        out.flush()
    }

    fun readFrame(input: DataInputStream): ByteArray {
        val len = input.readInt()
        if (len < 0 || len > MAX_FRAME) throw IOException("frame too large")
        return ByteArray(len).also { input.readFully(it) }
    }

    fun seal(key: ByteArray, type: Int, id: Long, payload: ByteArray): ByteArray {
        val plain = ByteBuffer.allocate(9 + payload.size).put(type.toByte()).putLong(id).put(payload).array()
        val nonce = ByteArray(12).also { random.nextBytes(it) }
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, nonce))
        return nonce + cipher.doFinal(plain)
    }

    /** Throws javax.crypto.AEADBadTagException if the key is wrong or the data was tampered with. */
    fun open(key: ByteArray, body: ByteArray): Message {
        if (body.size < 12 + 16 + 9) throw IOException("frame too short")
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, body, 0, 12))
        val plain = cipher.doFinal(body, 12, body.size - 12)
        val buf = ByteBuffer.wrap(plain)
        val type = buf.get().toInt() and 0xFF
        val id = buf.getLong()
        return Message(type, id, plain.copyOfRange(9, plain.size))
    }

    /** Decodes the base32 code shown by the PC ("ABCD-EFGH-..."); null if it is not a valid 32-byte key. */
    fun decodeCode(code: String): ByteArray? {
        val alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567"
        val clean = code.uppercase().filter { it.isLetterOrDigit() }
        val out = java.io.ByteArrayOutputStream()
        var buffer = 0
        var bits = 0
        for (c in clean) {
            val v = alphabet.indexOf(c)
            if (v < 0) return null
            buffer = (buffer shl 5) or v
            bits += 5
            if (bits >= 8) {
                out.write((buffer shr (bits - 8)) and 0xFF)
                bits -= 8
            }
        }
        val key = out.toByteArray()
        return if (key.size == 32) key else null
    }
}
