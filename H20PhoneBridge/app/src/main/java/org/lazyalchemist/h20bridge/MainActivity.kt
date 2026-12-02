package org.lazyalchemist.h20bridge

import android.Manifest
import android.app.Activity
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.os.SystemClock
import android.view.ViewGroup
import android.widget.*
import androidx.core.app.ActivityCompat
import com.polar.sdk.api.PolarBleApi
import com.polar.sdk.api.PolarBleApiCallback
import com.polar.sdk.api.PolarBleApiDefaultImpl
import com.polar.sdk.api.model.PolarDeviceInfo
import com.polar.sdk.api.model.PolarHrData
import okhttp3.*
import org.json.JSONObject
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.X509Certificate
import javax.net.ssl.*

class MainActivity : Activity() {
    private lateinit var serverField: EditText
    private lateinit var pinField: EditText
    private lateinit var codeField: EditText
    private lateinit var slotField: Spinner
    private lateinit var sensorField: EditText
    private lateinit var statusView: TextView
    private var api: PolarBleApi? = null
    private var socket: WebSocket? = null
    private var client: OkHttpClient? = null
    private var connectedDeviceId: String? = null
    private var streamStarted = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        buildUi()
        if (Build.VERSION.SDK_INT >= 31 &&
            (checkSelfPermission(Manifest.permission.BLUETOOTH_SCAN) != PackageManager.PERMISSION_GRANTED ||
             checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED)) {
            ActivityCompat.requestPermissions(this, arrayOf(Manifest.permission.BLUETOOTH_SCAN, Manifest.permission.BLUETOOTH_CONNECT), 10)
        }
        api = PolarBleApiDefaultImpl.defaultImplementation(applicationContext, setOf(
            PolarBleApi.PolarBleSdkFeature.FEATURE_HR,
        )).also { polar ->
            polar.setApiCallback(object : PolarBleApiCallback() {
                override fun deviceConnecting(info: PolarDeviceInfo) = show("正在連接 H10 ${info.deviceId}")
                override fun deviceConnected(info: PolarDeviceInfo) {
                    connectedDeviceId = info.deviceId
                    streamStarted = false
                    show("H10 已連線；等待 RR 資料")
                }
                override fun deviceDisconnected(info: PolarDeviceInfo) {
                    connectedDeviceId = null
                    streamStarted = false
                    show("H10 已中斷")
                }
                @Suppress("DEPRECATION")
                override fun hrNotificationReceived(identifier: String, data: PolarHrData) {
                    if (identifier != connectedDeviceId || !data.rrAvailable) return
                    val timestamp = SystemClock.elapsedRealtimeNanos() / 1_000_000.0
                    for (rr in data.rrsMs) {
                        socket?.send(JSONObject().put("type", "rr").put("phoneElapsedMs", timestamp)
                            .put("rrMs", rr).put("qualityGood", rr in 250.0..2500.0).toString())
                    }
                    if (data.rrsMs.isNotEmpty()) show("H10／內網：接收中；已傳送 RR 間期")
                }
            })
        }
    }

    private fun buildUi() {
        val root = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(24, 24, 24, 24) }
        root.addView(TextView(this).apply { text = "H20 生理資料橋接\n每支手機連一條 Polar H10"; textSize = 22f })
        serverField = field("PC 位址（例：192.168.1.10）", "192.168.1.10")
        pinField = field("PC 憑證 SHA-256 指紋（不含冒號）", "")
        codeField = field("配對碼", "LAZY-H20")
        slotField = Spinner(this).apply { adapter = ArrayAdapter(this@MainActivity, android.R.layout.simple_spinner_dropdown_item, listOf("參與者 A", "參與者 B")) }
        sensorField = field("Polar H10 ID（感測器標籤上的 ID）", "")
        root.addView(serverField); root.addView(pinField); root.addView(codeField); root.addView(slotField); root.addView(sensorField)
        root.addView(Button(this).apply { text = "連接 PC 與 H10"; setOnClickListener { connectAll() } })
        root.addView(Button(this).apply { text = "中止連線"; setOnClickListener { disconnectAll() } })
        statusView = TextView(this).apply { text = "尚未連線"; textSize = 17f }
        root.addView(statusView)
        setContentView(ScrollView(this).apply { addView(root, ViewGroup.LayoutParams(-1, -2)) })
    }

    private fun field(hintText: String, initial: String): EditText = EditText(this).apply {
        hint = hintText; setSingleLine(true); setText(initial); textSize = 15f
    }

    private fun connectAll() {
        if (Build.VERSION.SDK_INT >= 31 && checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED) {
            show("請先允許附近裝置權限"); return
        }
        val host = serverField.text.toString().trim()
        val pin = pinField.text.toString().trim().replace(":", "").uppercase()
        if (host.isBlank() || pin.length != 64 || !pin.all { it in "0123456789ABCDEF" }) { show("請填 PC 位址及 64 位 SHA-256 憑證指紋"); return }
        connectSocket(host, pin)
        val sensorId = sensorField.text.toString().trim()
        if (sensorId.isBlank()) { show("已連 PC；請輸入 H10 ID") ; return }
        try { api?.connectToDevice(sensorId) } catch (e: Exception) { show("H10 連線失敗：${e.message}") }
    }

    private fun connectSocket(host: String, expectedPin: String) {
        disconnectSocket()
        val manager = object : X509TrustManager {
            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
            override fun checkClientTrusted(chain: Array<out X509Certificate>, authType: String) = Unit
            override fun checkServerTrusted(chain: Array<out X509Certificate>, authType: String) {
                if (chain.isEmpty()) throw java.security.cert.CertificateException("Missing server certificate")
                val actual = MessageDigest.getInstance("SHA-256").digest(chain[0].encoded).joinToString("") { "%02X".format(it) }
                if (!actual.equals(expectedPin, ignoreCase = true)) throw java.security.cert.CertificateException("PC certificate pin mismatch")
            }
        }
        val ssl = SSLContext.getInstance("TLS").apply { init(null, arrayOf<TrustManager>(manager), SecureRandom()) }
        client = OkHttpClient.Builder().sslSocketFactory(ssl.socketFactory, manager)
            .hostnameVerifier { _, _ -> true }.build()
        val request = Request.Builder().url("wss://$host:43828/h20").build()
        socket = client!!.newWebSocket(request, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                val slot = if (slotField.selectedItemPosition == 0) "A" else "B"
                webSocket.send(JSONObject().put("type", "hello").put("code", codeField.text.toString().trim()).put("slot", slot).toString())
                show("PC WSS 已連線；正在連接 H10")
            }
            override fun onMessage(webSocket: WebSocket, text: String) {
                try {
                    val message = JSONObject(text)
                    if (message.optString("type") == "clockPing") {
                        webSocket.send(JSONObject().put("type", "clockPong")
                            .put("hostSendMs", message.getDouble("hostSendMs"))
                            .put("phoneElapsedMs", SystemClock.elapsedRealtimeNanos() / 1_000_000.0).toString())
                    } else if (message.optString("type") == "rejected") show("PC 拒絕連線：${message.optString("reason")}")
                } catch (e: Exception) { show("PC 訊息格式錯誤") }
            }
            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) { show("PC WSS 連線失敗：${t.message}") }
        })
    }

    private fun show(message: String) = runOnUiThread { statusView.text = message }
    private fun disconnectSocket() { socket?.close(1000, "user stop"); socket = null; client?.dispatcher?.executorService?.shutdown(); client = null }
    private fun disconnectAll() {
        connectedDeviceId?.let { try { api?.disconnectFromDevice(it) } catch (_: Exception) { } }
        connectedDeviceId = null; streamStarted = false; disconnectSocket(); show("已中止連線")
    }
    override fun onDestroy() { disconnectAll(); api?.shutDown(); api = null; super.onDestroy() }
}
