package io.listensphere.mobile.ui

import android.app.Application
import androidx.core.content.FileProvider
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import io.listensphere.mobile.BuildConfig
import io.listensphere.mobile.core.update.MobileUpdate
import io.listensphere.mobile.core.update.MobileUpdateService
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import java.io.File

class UpdateFileProvider : FileProvider()

internal data class MobileUpdateState(
    val status: String = "当前版本 ${BuildConfig.VERSION_NAME}",
    val busy: Boolean = false,
    val available: MobileUpdate? = null,
    val file: File? = null,
)

internal class MobileUpdateViewModel(application: Application) : AndroidViewModel(application) {
    private val service = MobileUpdateService(File(application.cacheDir, "updates"))
    private val mutableState = MutableStateFlow(MobileUpdateState())
    val state = mutableState.asStateFlow()

    fun check() {
        if (mutableState.value.busy) return
        mutableState.value = MobileUpdateState(status = "正在检查更新…", busy = true)
        viewModelScope.launch {
            try {
                val update = service.check(BuildConfig.VERSION_NAME)
                mutableState.value = MobileUpdateState(
                    status = if (update == null) "当前已是最新版本（${BuildConfig.VERSION_NAME}）。"
                        else "发现新版本 ${update.version}。",
                    available = update,
                )
            } catch (error: CancellationException) {
                throw error
            } catch (error: Exception) {
                mutableState.value = MobileUpdateState(status = "检查更新失败：${error.message}")
            }
        }
    }

    fun download() {
        val current = mutableState.value
        val update = current.available ?: return
        if (current.busy) return
        mutableState.value = current.copy(busy = true, file = null, status = "正在准备下载…")
        viewModelScope.launch {
            try {
                val file = service.download(update, ::report)
                mutableState.value = current.copy(file = file, status = "已校验 APK，可安装。")
            } catch (error: CancellationException) {
                throw error
            } catch (error: Exception) {
                mutableState.value = current.copy(status = "下载更新失败：${error.message}", file = null)
            }
        }
    }

    fun report(status: String) {
        mutableState.update { it.copy(status = status) }
    }
}
