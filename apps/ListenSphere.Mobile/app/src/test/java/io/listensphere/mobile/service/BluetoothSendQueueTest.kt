package io.listensphere.mobile.service

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.yield
import org.junit.Assert.assertEquals
import org.junit.Test

class BluetoothSendQueueTest {
    @Test
    fun slowWriteKeepsOnlyTheNewestFramesAndPreservesTheirTimestamps() = runBlocking {
        var now = 0L
        val queue = BluetoothSendQueue(480) { now }
        val sent = mutableListOf<Long>()
        val firstWrite = CompletableDeferred<Unit>()
        val writer = launch {
            queue.consume { frame, _ ->
                sent += frame.timestamp
                if (frame.timestamp == 0L) firstWrite.await()
            }
        }

        queue.offer(frame(0, now))
        yield()
        for (index in 1L..6L) {
            now = index * TEN_MILLIS
            queue.offer(frame(index * 480, now))
        }
        firstWrite.complete(Unit)
        yield()

        assertEquals(listOf(0L, 1_440L, 1_920L, 2_400L, 2_880L), sent)
        assertEquals(2L, queue.discardedFrames)
        writer.cancelAndJoin()
    }

    @Test
    fun aacFrameExpiresByAgeEvenWhenTheQueueNeverOverflows() = runBlocking {
        var now = 0L
        val queue = BluetoothSendQueue(1_024) { now }
        val sent = mutableListOf<Long>()
        queue.offer(frame(0, now))
        now = 5 * TEN_MILLIS
        val writer = launch { queue.consume { frame, _ -> sent += frame.timestamp } }
        yield()
        queue.offer(frame(1_024, now))
        yield()

        assertEquals(listOf(1_024L), sent)
        assertEquals(1L, queue.discardedFrames)
        writer.cancelAndJoin()
    }

    @Test
    fun reconnectUsesAnEmptyQueue() = runBlocking {
        val previous = BluetoothSendQueue(480) { 0L }
        previous.offer(frame(960, 0))
        previous.cancel()
        val sent = mutableListOf<Long>()
        val oldWriter = launch { previous.consume { frame, _ -> sent += frame.timestamp } }
        oldWriter.join()

        val next = BluetoothSendQueue(480) { 0L }
        val writer = launch { next.consume { frame, _ -> sent += frame.timestamp } }
        next.offer(frame(0, 0))
        yield()

        assertEquals(listOf(0L), sent)
        writer.cancelAndJoin()
    }

    @Test
    fun codecLookaheadIsMeasuredButDoesNotExpireAFreshlyEncodedFrame() = runBlocking {
        val now = 6 * TEN_MILLIS
        val queue = BluetoothSendQueue(1_024) { now }
        val captureAges = mutableListOf<Long>()
        queue.offer(EncodedBluetoothFrame(byteArrayOf(0), 0, 0f, capturedAtNanos = 0, readyAtNanos = now))
        val writer = launch { queue.consume { _, age -> captureAges += age } }
        yield()

        assertEquals(listOf(now), captureAges)
        assertEquals(0L, queue.discardedFrames)
        writer.cancelAndJoin()
    }

    private fun frame(timestamp: Long, capturedAt: Long) =
        EncodedBluetoothFrame(byteArrayOf(0), timestamp, 0f, capturedAt, capturedAt)

    private companion object {
        const val TEN_MILLIS = 10_000_000L
    }
}
