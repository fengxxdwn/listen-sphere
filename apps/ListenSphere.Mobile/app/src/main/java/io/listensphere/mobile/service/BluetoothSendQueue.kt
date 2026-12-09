package io.listensphere.mobile.service

import java.util.concurrent.atomic.AtomicLong
import kotlin.coroutines.coroutineContext
import kotlinx.coroutines.channels.BufferOverflow
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.ensureActive

internal data class EncodedBluetoothFrame(
    val payload: ByteArray,
    val timestamp: Long,
    val peak: Float,
    val capturedAtNanos: Long,
    val readyAtNanos: Long = System.nanoTime(),
)

internal class BluetoothSendQueue(
    frameSamples: Int,
    private val nowNanos: () -> Long = System::nanoTime,
) {
    private val discarded = AtomicLong()
    private val frames = Channel<EncodedBluetoothFrame>(
        capacity = SEND_BUDGET_SAMPLES / frameSamples,
        onBufferOverflow = BufferOverflow.DROP_OLDEST,
        onUndeliveredElement = { discarded.incrementAndGet() },
    )
    val discardedFrames: Long get() = discarded.get()

    fun offer(frame: EncodedBluetoothFrame) {
        frames.trySend(frame).getOrThrow()
    }

    suspend fun consume(send: suspend (EncodedBluetoothFrame, Long) -> Unit) {
        for (frame in frames) {
            coroutineContext.ensureActive()
            val sendAt = nowNanos()
            if (sendAt - frame.readyAtNanos > SEND_BUDGET_NANOS) {
                discarded.incrementAndGet()
                continue
            }
            send(frame, sendAt - frame.capturedAtNanos)
        }
    }

    fun cancel() = frames.cancel()

    private companion object {
        const val SEND_BUDGET_SAMPLES = 1_920 // 40 ms at 48 kHz
        const val SEND_BUDGET_NANOS = 40_000_000L
    }
}
