package io.listensphere.mobile.core.update

import android.os.SystemClock
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import org.json.JSONArray
import java.io.File
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest

internal data class MobileUpdate(
    val version: String,
    val fileName: String,
    val size: Long,
    val sha256: ByteArray,
)

internal class MobileUpdateService(private val directory: File) {
    suspend fun check(currentVersion: String): MobileUpdate? = withContext(Dispatchers.IO) {
        val current = versionParts(currentVersion) ?: error("当前版本号无效。")
        val releases = request("$GITHUB_API/releases?per_page=20", followRedirects = false) {
            JSONArray(inputStream.bufferedReader().use { it.readText() })
        }
        var best: MobileUpdate? = null
        var bestVersion = current
        for (index in 0 until releases.length()) {
            val release = releases.getJSONObject(index)
            if (release.optBoolean("draft") || (current[3] == 2 && release.optBoolean("prerelease"))) continue
            val tag = release.optString("tag_name")
            if (!tag.startsWith("v")) continue
            val version = tag.drop(1)
            val parts = versionParts(version) ?: continue
            if (compareVersions(parts, bestVersion) <= 0) continue
            val assets = release.getJSONArray("assets")
            val names = listOf("ListenSphere-Mobile-$version.apk", "ListenSphere-Mobile-debug-$version.apk")
            val update = names.firstNotNullOfOrNull { name ->
                (0 until assets.length()).firstNotNullOfOrNull { assetIndex ->
                    val asset = assets.getJSONObject(assetIndex)
                    val size = asset.optLong("size")
                    val digest = asset.optString("digest")
                    if (asset.optString("name") == name && asset.optString("state") == "uploaded" &&
                        asset.optString("browser_download_url") == "$GITHUB_DOWNLOAD/$tag/$name" &&
                        size > 0 && DIGEST.matches(digest)
                    ) {
                        MobileUpdate(version, name, size,
                            digest.substringAfter(':').chunked(2).map { it.toInt(16).toByte() }.toByteArray())
                    } else null
                }
            } ?: continue
            bestVersion = parts
            best = update
        }
        best
    }

    suspend fun download(
        update: MobileUpdate,
        status: (String) -> Unit,
    ): File = withContext(Dispatchers.IO) {
        directory.mkdirs()
        val destinations = listOf(
            "服务器" to MIRROR,
            "GitHub" to GITHUB_DOWNLOAD,
        )
        for ((source, base) in destinations) {
            val temporary = File.createTempFile("update-", ".part", directory)
            try {
                status("正在从${source}下载…")
                val start = SystemClock.elapsedRealtime()
                request("$base/v${update.version}/${update.fileName}", followRedirects = base != MIRROR) {
                    if (contentLengthLong >= 0 && contentLengthLong != update.size) {
                        throw IOException("下载大小与发布记录不一致。")
                    }
                    val hash = MessageDigest.getInstance("SHA-256")
                    val buffer = ByteArray(64 * 1024)
                    var received = 0L
                    var lastPercent = 0L
                    inputStream.use { input ->
                        temporary.outputStream().use { output ->
                            while (true) {
                                coroutineContext.ensureActive()
                                if (SystemClock.elapsedRealtime() - start >= DOWNLOAD_LIMIT_MS) {
                                    throw IOException("下载超时。")
                                }
                                val count = input.read(buffer)
                                if (count < 0) break
                                received += count
                                if (received > update.size) throw IOException("下载大小超出发布记录。")
                                output.write(buffer, 0, count)
                                hash.update(buffer, 0, count)
                                val percent = (100.0 * received / update.size).toLong().coerceAtMost(99L)
                                if (percent != lastPercent) {
                                    status("正在从${source}下载… $percent%")
                                    lastPercent = percent
                                }
                            }
                        }
                    }
                    if (received != update.size || !MessageDigest.isEqual(hash.digest(), update.sha256)) {
                        throw IOException("APK 大小或 SHA-256 校验失败。")
                    }
                }
                coroutineContext.ensureActive()
                val verified = File(directory, update.fileName)
                if (!temporary.renameTo(verified)) throw IOException("无法保存已验证的 APK。")
                return@withContext verified
            } catch (error: IOException) {
                coroutineContext.ensureActive()
                if (base != MIRROR) throw error
            } finally {
                temporary.delete()
            }
        }
        error("没有可用的下载源。")
    }

    private inline fun <T> request(
        address: String,
        followRedirects: Boolean,
        read: HttpURLConnection.() -> T,
    ): T {
        val connection = URL(address).openConnection() as HttpURLConnection
        try {
            connection.connectTimeout = 8_000
            connection.readTimeout = 15_000
            connection.instanceFollowRedirects = followRedirects
            connection.setRequestProperty("User-Agent", "ListenSphere-Mobile")
            if (connection.responseCode != HttpURLConnection.HTTP_OK) {
                throw IOException("服务器响应 HTTP ${connection.responseCode}。")
            }
            return connection.read()
        } finally {
            connection.disconnect()
        }
    }

    private companion object {
        const val GITHUB_API = "https://api.github.com/repos/fengxxdwn/listen-sphere"
        const val GITHUB_DOWNLOAD = "https://github.com/fengxxdwn/listen-sphere/releases/download"
        const val MIRROR = "http://8.137.86.44/listensphere/releases"
        const val DOWNLOAD_LIMIT_MS = 15 * 60_000L
        val VERSION = Regex("""(\d+)\.(\d+)\.(\d+)(?:-(beta|rc)\.(\d+))?""")
        val DIGEST = Regex("sha256:[0-9a-fA-F]{64}")

        fun versionParts(value: String): List<Int>? {
            val match = VERSION.matchEntire(value) ?: return null
            val (major, minor, patch, channel, revision) = match.destructured
            val rank = when (channel) {
                "beta" -> 0
                "rc" -> 1
                else -> 2
            }
            return listOf(major.toIntOrNull() ?: return null, minor.toIntOrNull() ?: return null,
                patch.toIntOrNull() ?: return null, rank, (revision.ifEmpty { "0" }).toIntOrNull() ?: return null)
        }

        fun compareVersions(left: List<Int>, right: List<Int>): Int {
            for (index in left.indices) {
                val difference = left[index].compareTo(right[index])
                if (difference != 0) return difference
            }
            return 0
        }
    }
}
