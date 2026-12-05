package io.listensphere.mobile.core.network

import android.annotation.SuppressLint
import android.bluetooth.BluetoothManager
import android.content.Context
import android.os.SystemClock
import io.listensphere.mobile.core.model.BluetoothPeer
import io.listensphere.mobile.core.model.BluetoothControllerCapabilities
import io.listensphere.mobile.core.protocol.GuidWire
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.launch
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withTimeoutOrNull
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.nio.charset.StandardCharsets
import java.util.UUID

data class BluetoothProbeResult(
    val controllerId: UUID?,
    val controllerName: String,
    val capabilities: BluetoothControllerCapabilities,
    val elapsedMilliseconds: Long = 0,
)

class BluetoothRfcommProbeClient(context: Context) {
    companion object {
        val SERVICE_ID: UUID = UUID.fromString("d8409f76-1c4f-4d6c-a34b-77d80e71f12a")
        private const val PROBE_TIMEOUT_MS = 8_000L
    }

    private val adapter = context.getSystemService(BluetoothManager::class.java)?.adapter

    @SuppressLint("MissingPermission")
    suspend fun probe(peer: BluetoothPeer): BluetoothProbeResult {
        val activeAdapter = adapter ?: error("此手机不支持蓝牙。")
        check(activeAdapter.isEnabled) { "请先开启手机蓝牙。" }
        val socket = activeAdapter
            .getRemoteDevice(peer.address)
            .createRfcommSocketToServiceRecord(SERVICE_ID)
        val startedAt = SystemClock.elapsedRealtime()
        socket.use {
            return withTimeoutOrNull(PROBE_TIMEOUT_MS) {
                coroutineScope {
                    suspendCancellableCoroutine { continuation ->
                        // Closing the socket unblocks connect() and readFully() on cancellation.
                        continuation.invokeOnCancellation { runCatching { socket.close() } }
                        launch(Dispatchers.IO) {
                            continuation.resumeWith(runCatching {
                                try {
                                    socket.connect()
                                } catch (error: IOException) {
                                    throw IOException("RFCOMM 连接失败，请检查电脑蓝牙、系统配对和主控服务。", error)
                                }
                                val output = DataOutputStream(socket.outputStream)
                                BluetoothHandshakeCodec.writeRequest(output, BluetoothHandshakeCodec.MODE_PROBE)
                                output.flush()
                                readBluetoothProbeResponse(DataInputStream(socket.inputStream))
                                    .copy(elapsedMilliseconds = SystemClock.elapsedRealtime() - startedAt)
                            })
                        }
                    }
                }
            } ?: throw IOException("蓝牙检查超时，请确认主控端正在监听，再靠近电脑重试。")
        }
    }
}

internal fun readBluetoothProbeResponse(input: DataInputStream): BluetoothProbeResult {
    val responseMagic = ByteArray(4)
    input.readFully(responseMagic)
    if (!responseMagic.contentEquals(BluetoothHandshakeCodec.magic)) {
        throw IOException("主控端返回了无效的蓝牙握手响应。")
    }
    val major = input.readUnsignedByte()
    val flags = input.readUnsignedByte()
    if (major != 1) {
        throw IOException("主控端蓝牙协议版本不兼容：$major。")
    }
    val nameLength = input.readUnsignedShort()
    if (nameLength !in 1..512) {
        throw IOException("主控端名称长度无效。")
    }
    val name = ByteArray(nameLength)
    input.readFully(name)
    val certificateLength = input.readUnsignedShort()
    if (certificateLength !in 0..8192) throw IOException("主控端身份凭据长度无效。")
    if (certificateLength > 0) input.readFully(ByteArray(certificateLength))
    val codecMask = input.readInt()
    val channelMask = input.readUnsignedByte()
    val controllerId = if (flags and 0x02 != 0) {
        GuidWire.fromDotNetBytes(ByteArray(16).also(input::readFully))
    } else {
        null
    }
    return BluetoothProbeResult(
        controllerId,
        String(name, StandardCharsets.UTF_8),
        BluetoothControllerCapabilities(codecMask, channelMask),
    )
}
