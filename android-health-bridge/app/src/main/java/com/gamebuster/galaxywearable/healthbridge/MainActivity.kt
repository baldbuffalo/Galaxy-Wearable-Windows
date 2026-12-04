package com.gamebuster.galaxywearable.healthbridge

import android.os.Bundle
import android.view.Gravity
import android.view.ViewGroup
import android.widget.Button
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import androidx.activity.ComponentActivity
import androidx.activity.result.ActivityResultLauncher
import androidx.health.connect.client.HealthConnectClient
import androidx.health.connect.client.PermissionController
import androidx.health.connect.client.permission.HealthPermission
import androidx.health.connect.client.records.StepsRecord
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.ByteArrayOutputStream
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.nio.charset.StandardCharsets
import java.time.Instant
import java.time.ZoneOffset
import java.time.ZoneId
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean
import kotlinx.coroutines.runBlocking
import org.json.JSONArray
import org.json.JSONObject

class MainActivity : ComponentActivity() {
    private lateinit var statusText: TextView
    private lateinit var permissionButton: Button
    private lateinit var serverButton: Button
    private var serverSocket: ServerSocket? = null
    private val serverRunning = AtomicBoolean(false)
    private var healthConnectClient: HealthConnectClient? = null

    private val requiredPermissions = setOf(
        HealthPermission.getWritePermission(StepsRecord::class)
    )

    private val permissionLauncher: ActivityResultLauncher<Set<String>> =
        registerForActivityResult(PermissionController.createRequestPermissionResultContract()) {
            refreshStatus()
        }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        val content = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.TOP
            setPadding(28, 32, 28, 28)
        }
        val heading = TextView(this).apply {
            text = "Galaxy Wearable Health Bridge"
            textSize = 23f
        }
        statusText = TextView(this).apply {
            textSize = 15f
            setPadding(0, 20, 0, 20)
        }
        permissionButton = Button(this).apply {
            text = "Grant Samsung Health sync permission"
            setOnClickListener { requestHealthPermission() }
        }
        serverButton = Button(this).apply {
            text = "Start local bridge"
            setOnClickListener {
                if (serverRunning.get()) stopBridge() else startBridge()
            }
        }
        val instructions = TextView(this).apply {
            textSize = 13f
            setPadding(0, 20, 0, 0)
            text = "This helper writes genuine Galaxy Fit3 step intervals to Android Health Connect. " +
                "Samsung Health can import those records when Health Connect sync is enabled and Samsung Health has permission to read Steps."
        }
        content.addView(heading)
        content.addView(statusText)
        content.addView(permissionButton)
        content.addView(serverButton)
        content.addView(instructions)
        setContentView(ScrollView(this).apply { addView(content) })

        refreshStatus()
    }

    private fun requestHealthPermission() {
        val status = HealthConnectClient.getSdkStatus(
            this,
            HealthConnectClient.DEFAULT_PROVIDER_PACKAGE_NAME
        )
        if (status != HealthConnectClient.SDK_AVAILABLE) {
            statusText.text = "Health Connect is not available in this Android environment. Install or enable the Health Connect provider first."
            return
        }
        permissionLauncher.launch(requiredPermissions)
    }

    private fun refreshStatus() {
        val status = HealthConnectClient.getSdkStatus(
            this,
            HealthConnectClient.DEFAULT_PROVIDER_PACKAGE_NAME
        )
        if (status != HealthConnectClient.SDK_AVAILABLE) {
            healthConnectClient = null
            statusText.text = "Health Connect provider unavailable (status $status)."
            permissionButton.isEnabled = false
            serverButton.isEnabled = false
            return
        }

        healthConnectClient = HealthConnectClient.getOrCreate(this)
        val granted = runCatching {
            runBlocking { healthConnectClient!!.permissionController.getGrantedPermissions() }
        }.getOrDefault(emptySet())
        val stepsGranted = granted.containsAll(requiredPermissions)
        statusText.text = if (stepsGranted) {
            "Health Connect is available. Steps write permission is granted.\n\n" +
                "Windows endpoint: http://127.0.0.1:18765/status\n" +
                "ADB forwarding: adb forward tcp:18765 tcp:18765"
        } else {
            "Health Connect is available, but the bridge does not yet have permission to write Steps."
        }
        permissionButton.isEnabled = !stepsGranted
        serverButton.isEnabled = stepsGranted
    }

    private fun startBridge() {
        if (!requiredPermissionsGranted()) {
            statusText.text = "Grant Steps write permission before starting the bridge."
            return
        }
        if (!serverRunning.compareAndSet(false, true)) return

        val socket = ServerSocket()
        try {
            socket.reuseAddress = true
            socket.bind(InetSocketAddress(InetAddress.getByName("127.0.0.1"), PORT), 16)
            serverSocket = socket
        } catch (error: Exception) {
            serverRunning.set(false)
            runCatching { socket.close() }
            statusText.text = "Could not open local port $PORT: ${error.message}"
            return
        }

        serverButton.text = "Stop local bridge"
        statusText.text = "Bridge listening on 127.0.0.1:$PORT\n\n" +
            "On the Windows/WSL host run:\nadb forward tcp:$PORT tcp:$PORT\n\n" +
            "Then test http://127.0.0.1:$PORT/status"
        Thread({
            while (serverRunning.get()) {
                try {
                    val client = socket.accept()
                    Thread({ handleClient(client) }, "health-bridge-client").start()
                } catch (_: Exception) {
                    if (serverRunning.get()) {
                        runOnUiThread { statusText.text = "The local bridge stopped after a socket error." }
                    }
                }
            }
        }, "health-bridge-listener").apply {
            isDaemon = true
            start()
        }
    }

    private fun stopBridge() {
        serverRunning.set(false)
        runCatching { serverSocket?.close() }
        serverSocket = null
        serverButton.text = "Start local bridge"
        refreshStatus()
    }

    private fun requiredPermissionsGranted(): Boolean = runCatching {
        runBlocking {
            healthConnectClient?.permissionController?.getGrantedPermissions()?.containsAll(requiredPermissions) == true
        }
    }.getOrDefault(false)

    private fun handleClient(socket: Socket) {
        socket.use { client ->
            client.soTimeout = 15_000
            val input = BufferedInputStream(client.getInputStream())
            val output = BufferedOutputStream(client.getOutputStream())
            try {
                val request = readRequest(input)
                val response = when {
                    request.method == "GET" && request.path == "/status" -> statusResponse()
                    request.method == "POST" && request.path == "/v1/steps" -> importSteps(request.body)
                    else -> HttpResponse(404, JSONObject().put("ok", false).put("error", "Not found"))
                }
                writeResponse(output, response)
            } catch (error: Exception) {
                runCatching {
                    writeResponse(output, HttpResponse(
                        400,
                        JSONObject().put("ok", false).put("error", error.message ?: "Invalid request")
                    ))
                }
            }
        }
    }

    private data class HttpRequest(val method: String, val path: String, val body: ByteArray)
    private data class HttpResponse(val status: Int, val json: JSONObject)

    private fun readRequest(input: BufferedInputStream): HttpRequest {
        val headers = ByteArrayOutputStream()
        var matched = 0
        val delimiter = byteArrayOf(13, 10, 13, 10)
        while (headers.size() < 16_384) {
            val next = input.read()
            if (next < 0) error("Connection closed before HTTP headers completed")
            headers.write(next)
            matched = when {
                next == delimiter[matched].toInt() -> matched + 1
                next == delimiter[0].toInt() -> 1
                else -> 0
            }
            if (matched == delimiter.size) break
        }
        if (matched != delimiter.size) error("HTTP headers are too large")

        val headerLines = headers.toByteArray().toString(StandardCharsets.ISO_8859_1)
            .split("\r\n")
        val requestLine = headerLines.firstOrNull()?.split(' ') ?: error("Missing HTTP request line")
        if (requestLine.size < 2) error("Malformed HTTP request line")
        val headerMap = headerLines.drop(1).mapNotNull { line ->
            val split = line.indexOf(':')
            if (split <= 0) null else line.substring(0, split).trim().lowercase() to line.substring(split + 1).trim()
        }.toMap()
        val length = headerMap["content-length"]?.toIntOrNull() ?: 0
        if (length !in 0..MAX_BODY_BYTES) error("HTTP body length is invalid")
        val body = ByteArray(length)
        var offset = 0
        while (offset < length) {
            val count = input.read(body, offset, length - offset)
            if (count < 0) error("HTTP body ended early")
            offset += count
        }
        return HttpRequest(requestLine[0].uppercase(), requestLine[1], body)
    }

    private fun statusResponse(): HttpResponse {
        val available = HealthConnectClient.getSdkStatus(
            this,
            HealthConnectClient.DEFAULT_PROVIDER_PACKAGE_NAME
        ) == HealthConnectClient.SDK_AVAILABLE
        val granted = requiredPermissionsGranted()
        return HttpResponse(200, JSONObject()
            .put("ok", true)
            .put("healthConnectAvailable", available)
            .put("stepsWriteGranted", granted)
            .put("bridgeVersion", "1.0"))
    }

    private fun importSteps(body: ByteArray): HttpResponse {
        if (!requiredPermissionsGranted()) {
            return HttpResponse(403, JSONObject().put("ok", false).put("error", "Steps write permission has not been granted"))
        }
        val json = JSONObject(body.toString(StandardCharsets.UTF_8))
        val source = json.optString("source", "Galaxy Fit3")
        val array = json.optJSONArray("records") ?: error("records array is required")
        if (array.length() !in 1..MAX_RECORDS) error("records must contain between 1 and $MAX_RECORDS items")

        val records = ArrayList<StepsRecord>(array.length())
        for (index in 0 until array.length()) {
            val item = array.getJSONObject(index)
            val count = item.getLong("count")
            require(count in 1L..1_000_000L) { "Invalid step count" }
            val start = Instant.parse(item.getString("startTime"))
            val end = Instant.parse(item.getString("endTime"))
            require(end.isAfter(start) && end.toEpochMilli() - start.toEpochMilli() <= 10 * 60_000L) {
                "Step interval duration is invalid"
            }
            require(start.toEpochMilli() <= System.currentTimeMillis() + 5 * 60_000L) {
                "Step interval is too far in the future"
            }
            val sourceKey = "${source}:${start.toEpochMilli()}"
            val id = UUID.nameUUIDFromBytes(sourceKey.toByteArray(StandardCharsets.UTF_8)).toString()
            val offset = ZoneId.systemDefault().rules.getOffset(start)
            records += StepsRecord(
                count = count,
                startTime = start,
                endTime = end,
                startZoneOffset = offset,
                endZoneOffset = offset,
                metadata = androidx.health.connect.client.records.metadata.Metadata.autoRecorded(
                    clientRecordId = id,
                    clientRecordVersion = System.currentTimeMillis(),
                    device = androidx.health.connect.client.records.metadata.Device(
                        type = androidx.health.connect.client.records.metadata.Device.TYPE_WATCH,
                        manufacturer = "Samsung",
                        model = "Galaxy Fit3"
                    )
                )
            )
        }

        val client = healthConnectClient ?: HealthConnectClient.getOrCreate(this)
        val inserted = runBlocking { client.insertRecords(records) }
        return HttpResponse(200, JSONObject()
            .put("ok", true)
            .put("acceptedRecords", inserted.recordIdsList.size)
            .put("source", source)
            .put("destination", "Android Health Connect"))
    }

    private fun writeResponse(output: BufferedOutputStream, response: HttpResponse) {
        val body = response.json.toString().toByteArray(StandardCharsets.UTF_8)
        val reason = when (response.status) {
            200 -> "OK"
            400 -> "Bad Request"
            403 -> "Forbidden"
            404 -> "Not Found"
            else -> "Service Unavailable"
        }
        val header = "HTTP/1.1 ${response.status} $reason\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            "Content-Length: ${body.size}\r\n" +
            "Connection: close\r\n\r\n"
        output.write(header.toByteArray(StandardCharsets.US_ASCII))
        output.write(body)
        output.flush()
    }

    override fun onDestroy() {
        stopBridge()
        super.onDestroy()
    }

    companion object {
        private const val PORT = 18765
        private const val MAX_BODY_BYTES = 2 * 1024 * 1024
        private const val MAX_RECORDS = 2_000
    }
}
