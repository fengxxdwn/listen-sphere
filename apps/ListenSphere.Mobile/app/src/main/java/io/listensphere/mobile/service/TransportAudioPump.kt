package io.listensphere.mobile.service

import android.os.SystemClock
import android.util.Log
import io.listensphere.mobile.core.audio.AacLcEncoder
import io.listensphere.mobile.core.audio.BluetoothPcm16Encoder
import io.listensphere.mobile.core.audio.FloatAudioCapture
import io.listensphere.mobile.core.audio.ImaAdpcmEncoder
import io.listensphere.mobile.core.audio.UdpAudioSender
import io.listensphere.mobile.core.model.BluetoothStreamCodec
import io.listensphere.mobile.core.network.BluetoothAudioSession
import io.listensphere.mobile.core.network.ListenSphereControlClient
import kotlin.coroutines.coroutineContext
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.selects.select

internal suspend fun TransportSession.streamBluetooth(
    capture: FloatAudioCapture,
    session: BluetoothAudioSession,
) = coroutineScope {
    val frameSamples = BluetoothAudioSession.frameSamples(session.codec)
    val frames = BluetoothSendQueue(frameSamples)
    val traceSession = SystemClock.elapsedRealtime()
    val control = async(Dispatchers.IO) { session.awaitControllerDisconnect() }
    val audio = async(Dispatchers.IO) {
        var framesSent = 0L
        var bytesSent = 0L
        var lastUiUpdate = 0L
        var lastTrace = traceSession
        var maxCaptureToSendNanos = 0L
        var maxQueueWaitNanos = 0L
        var maxWriteNanos = 0L
        frames.consume { frame, captureToSendNanos ->
            val writeStartedAt = System.nanoTime()
            session.sendFrame(frame.payload, frame.timestamp)
            maxWriteNanos = maxOf(maxWriteNanos, System.nanoTime() - writeStartedAt)
            maxCaptureToSendNanos = maxOf(maxCaptureToSendNanos, captureToSendNanos)
            val queueWaitNanos = captureToSendNanos - (frame.readyAtNanos - frame.capturedAtNanos)
            maxQueueWaitNanos = maxOf(maxQueueWaitNanos, queueWaitNanos)
            framesSent++
            bytesSent += frame.payload.size + 16L
            val now = SystemClock.elapsedRealtime()
            if (now - lastTrace >= 1_000) {
                Log.d("ListenSphereBluetooth", "session=$traceSession codec=${session.codec} " +
                    "channels=${session.channelMode.channels} sent=$framesSent " +
                    "dropped=${frames.discardedFrames} captureToSendMaxMs=${maxCaptureToSendNanos / 1_000_000} " +
                    "queueWaitMaxMs=${maxQueueWaitNanos / 1_000_000} " +
                    "writeMaxMs=${maxWriteNanos / 1_000_000}")
                lastTrace = now
                maxCaptureToSendNanos = 0L
                maxQueueWaitNanos = 0L
                maxWriteNanos = 0L
            }
            if (now - lastUiUpdate >= 100) {
                mutableStatus.value = mutableStatus.value.copy(
                    peak = frame.peak,
                    framesSent = framesSent,
                    datagramsSent = framesSent,
                    bytesSent = bytesSent,
                )
                lastUiUpdate = now
            }
        }
    }
    val captureJob = launch(Dispatchers.IO) { encodeBluetoothAudio(capture, session, frames) }
    try {
        select<Unit> {
            control.onAwait { }
            audio.onAwait { }
        }
    } finally {
        // Closing the socket unblocks a pending RFCOMM read when the user stops
        // streaming or the audio writer fails.
        session.close()
        frames.cancel()
        control.cancel()
        audio.cancel()
        captureJob.cancel()
        capture.stop()
    }
}

private suspend fun encodeBluetoothAudio(
    capture: FloatAudioCapture,
    session: BluetoothAudioSession,
    frames: BluetoothSendQueue,
) {
    val stereo = FloatArray(960)
    val channels = session.channelMode.channels
    val pcm = ByteArray(BluetoothPcm16Encoder.outputBytes(channels))
    val adpcm = if (session.codec == BluetoothStreamCodec.IMA_ADPCM) {
        ByteArray(ImaAdpcmEncoder.encodedBytes(channels))
    } else null
    val aacEncoder = if (session.codec == BluetoothStreamCodec.AAC) AacLcEncoder(channels) else null
    var timestamp = 0L
    try {
        while (true) {
            coroutineContext.ensureActive()
            val peak = capture.readStereoFrame(stereo)
            val capturedAt = System.nanoTime()
            BluetoothPcm16Encoder.encode(stereo, pcm, channels)
            when (session.codec) {
                BluetoothStreamCodec.PCM16 -> {
                    frames.offer(EncodedBluetoothFrame(pcm.copyOf(), timestamp, peak, capturedAt))
                }
                BluetoothStreamCodec.IMA_ADPCM -> {
                    val encoded = requireNotNull(adpcm)
                    ImaAdpcmEncoder.encode(pcm, encoded, channels)
                    frames.offer(EncodedBluetoothFrame(encoded.copyOf(), timestamp, peak, capturedAt))
                }
                BluetoothStreamCodec.AAC -> requireNotNull(aacEncoder).offer(pcm, capturedAt)?.let { unit ->
                    frames.offer(EncodedBluetoothFrame(unit.payload, unit.timestamp, peak, unit.capturedAtNanos))
                }
                else -> error("Unsupported Bluetooth audio codec")
            }
            timestamp += BluetoothAudioSession.FRAME_SAMPLES
        }
    } finally {
        aacEncoder?.close()
    }
}

internal suspend fun TransportSession.streamUntilDisconnected(
    client: ListenSphereControlClient,
    capture: FloatAudioCapture,
    sender: UdpAudioSender,
) = coroutineScope {
    launch {
        client.heartbeatLoop { roundTrip ->
            mutableStatus.value = mutableStatus.value.copy(
                roundTripMilliseconds = roundTrip,
            )
        }
    }
    val samples = FloatArray(960)
    var timestamp = 0L
    var lastUiUpdate = 0L
    while (true) {
        coroutineContext.ensureActive()
        val peak = capture.readStereoFrame(samples)
        sender.sendFrame(samples, timestamp)
        timestamp += 480
        val now = android.os.SystemClock.elapsedRealtime()
        if (now - lastUiUpdate >= 100) {
            val stats = sender.statistics
            mutableStatus.value = mutableStatus.value.copy(
                peak = peak,
                framesSent = stats.framesSent,
                datagramsSent = stats.datagramsSent,
                bytesSent = stats.bytesSent,
            )
            lastUiUpdate = now
        }
    }
}
