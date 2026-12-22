package io.lorevpn

import android.content.res.Resources
import android.graphics.BitmapFactory
import androidx.compose.animation.core.*
import androidx.compose.foundation.*
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.*
import androidx.compose.ui.graphics.drawscope.*
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.*
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.unit.*
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.text.Normalizer
import java.util.zip.InflaterInputStream
import kotlin.math.*

internal val Motion = staticCompositionLocalOf { true }
private val panel = Color(0xff141819)
private val ink = Color(0xffecf1f0)
private val muted = Color(0xffa4afae)

@Composable
internal fun TerminalTheme(content: @Composable (Color, (Color) -> Unit, (Boolean) -> Unit) -> Unit) {
    val context = LocalContext.current
    val prefs = remember { context.getSharedPreferences("appearance", 0) }
    var color by remember { mutableStateOf(Color(prefs.getInt("accent", 0xff9dfb68.toInt()))) }
    var animated by remember { mutableStateOf(prefs.getBoolean("motion", true)) }
    val dark = Color(0xff090c0d)
    val scheme = darkColorScheme(
        primary = color, onPrimary = if (color.luminance() > .19f) dark else Color.White,
        secondary = color, background = dark, surface = panel, onBackground = ink, onSurface = ink,
        surfaceVariant = Color(0xff212829), onSurfaceVariant = muted, outline = Color(0xff465052),
        surfaceContainer = panel, surfaceContainerHigh = Color(0xff1a2021),
        primaryContainer = color.copy(alpha = .14f).compositeOver(panel), onPrimaryContainer = ink,
        error = Color(0xffff929d)
    )
    val shape = RoundedCornerShape(8.dp)
    CompositionLocalProvider(Motion provides animated) {
        MaterialTheme(colorScheme = scheme, shapes = Shapes(shape, shape, shape, shape, shape)) {
            content(color, { color = it; prefs.edit().putInt("accent", it.toArgb()).apply() },
                { animated = it; prefs.edit().putBoolean("motion", it).apply() })
        }
    }
}

@Composable
internal fun Mono(text: String, color: Color = MaterialTheme.colorScheme.primary, size: Int = 12) {
    Text(text, fontFamily = FontFamily.Monospace, color = color, fontSize = size.sp)
}

@Composable
internal fun Appearance(accent: Color, change: (Color) -> Unit, animate: (Boolean) -> Unit) {
    val presets = listOf(0xff9dfb68, 0xff45e1cf, 0xff56bfff, 0xffbd9bff, 0xffff4269, 0xffffb664)
    val hsv = FloatArray(3).also { android.graphics.Color.colorToHSV(accent.toArgb(), it) }
    val wheel = remember { Brush.sweepGradient((0..12).map { Color.hsv((it * 30).toFloat(), .94f, 1f) }) }
    Column(Modifier.fillMaxWidth().background(panel, RoundedCornerShape(8.dp)).padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)) {
        Mono("01  /  ОФОРМЛЕНИЕ")
        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(16.dp)) {
            Canvas(Modifier.size(132.dp).semantics { contentDescription = "Цветовой круг" }
                .pointerInput(Unit) {
                    awaitEachGesture {
                        val down = awaitFirstDown()
                        fun choose(p: Offset) {
                            val d = p - Offset(size.width / 2f, size.height / 2f)
                            val hue = (atan2(d.y, d.x) * 180f / PI.toFloat() + 360f) % 360f
                            change(Color.hsv(hue, (d.getDistance() / (size.width / 2f)).coerceIn(0f, 1f) * .94f, 1f))
                        }
                        down.consume()
                        choose(down.position)
                        while (true) {
                            val touch = awaitPointerEvent().changes.firstOrNull { it.id == down.id } ?: break
                            touch.consume()
                            choose(touch.position)
                            if (!touch.pressed) break
                        }
                    }
                }) {
                val r = size.minDimension / 2
                drawCircle(wheel)
                drawCircle(Brush.radialGradient(listOf(Color.White, Color.White.copy(alpha = 0f)), radius = r))
                val a = hsv[0] * PI.toFloat() / 180f
                val point = center + Offset(cos(a), sin(a)) * (r * min(1f, hsv[1] / .94f))
                drawCircle(Color.Black, 7.dp.toPx(), point, style = Stroke(3.dp.toPx()))
                drawCircle(Color.White, 7.dp.toPx(), point, style = Stroke(1.5.dp.toPx()))
            }
            Column(Modifier.weight(1f)) {
                Mono("#%06X".format(accent.toArgb() and 0xffffff), accent, 15)
                presets.chunked(3).forEach { group ->
                    Row {
                        group.forEach { rgb ->
                            val c = Color(rgb)
                            Box(Modifier.weight(1f).height(44.dp).clickable { change(c) }
                                .semantics { contentDescription = "Цвет #%06X".format(c.toArgb() and 0xffffff) },
                                contentAlignment = Alignment.Center) {
                                Box(Modifier.size(24.dp).background(c, CircleShape))
                            }
                        }
                    }
                }
            }
        }
        Row(verticalAlignment = Alignment.CenterVertically) {
            Text("Анимации", Modifier.weight(1f))
            Switch(checked = Motion.current, onCheckedChange = animate)
        }
    }
}

// Same 4-bit alpha mask used by the desktop IdentitySeal.
private val eye by lazy {
    InflaterInputStream(android.util.Base64.decode("eNqtVk1vE0cYntklPc+HHa47M0Zw9O6sTduTv3Yj1At4/ZHc2iT2Jr1BSWzSHppKie1wLcSGW9UqCfSKCjjtsUKIXquqgZ/Q/9CZ9UecUCepxFhae9fz7vvxPO8zLwAfdJn6gjCEECD1ufCCgNvpsFqt17Y2reRFjTABCSdLZUJIx8kSyY3/H7GdURcKLhIsS/t+CTP7iu+Xg6VgrR5WCoSdY8RZNutX/Bq27XTFrwSu32h1vDUBzs0SRSFZg/KMFj7b5hLAGGGsAAjywdbc9a0lmS7K1LJQ9WFkao4GMATPOlJQcr130NtpHuy2eg+7nScPt7Y3HQvCqbBRDpDBaQxCpOLV+zCMPowrO2M63jo/jFMflcppfz4Mq/7asud7pQw1k3BqegZVSNlX5zf8r/devnv3T//nJ3/0+++ODl/98uj7ahjW+H9j4AohnAyVLnWJIx2bMSyFkHnp5ApZ13Ulzlrv13/A58zAszRltFyTm8CknBNuTaEJYJYJeLD2ndqw0Pv16M3hm8PDt7/1y9VO52n/efdgbpkEteIpNAgo5qRlynjtDifED+peoVAqe6XtMFeplKthvRJWl2mt9RV7nygYCGPIJwU/xEj34ASn1e/3MNS7AExdu60TnNv4+/XrnbDTO3rZf3X3W0CNhd3t/RcNH8XK8Yk8ISGUZ21GZpsFfbvwTdhq7oUr9xutZqt5hwDa2+0cvmzvMWd1wZ7EmxBg2wIBHRc4xQukY9UXRdwkgvQUUZLWjLLWayZ9r9ldv6leMLfeWKhEKSdncNorlTIQwYmKmFQxEsrVbtQwl758/OjFs1sI1hd+7x89zSPtLnGj2dp98Pm1T1aO7YiICUd9CxHZQYYgZAwZRBCsSKP+sYyk5JwnhaDSGVUGWeCkgsTzhSAbyYssxGOjbQYBuaQmyJgqOgNS67aH4F1e6Pf/+kFvT7f33z5fHG77rN3qttc9d9j8BtY4EBDUykO+z6RcIXMKSCOWzy+X3aEYXC+XlkvlBMXWuJYRFSY7CmKqVEOqLK3JmoOJMCM8TKNy7+bY7PLO3v5+reKlPu32HtZGlq5Xqq6k78IhVYDyayCz2bw9LsDH1XojrC/VZ1fq9UZjGL1RDtca4XyBM3yiJyb7S5c+qjCaVC1FYlWLwUYjFnmNB3IxS8amKVFotBp+ItHo5IdFhlcSUuYLogD1LpW2ggUYNzrtuc3M+NWzjXa7u7Oxeq/5qH0r8glpfKP3Y7646nEtzVrtoMZCcZaM7SDEFtILa3UbPKIqSP0ERkZD3TeQEh2aPaYCWYwnEm4xfTM/OJbwFQzHDRBROooCm7Pp3k/zeTbqZ1R78vT+/cerfz7T7QzR1aUVQbmtGoDqWmELRmFY0CR5W7KYMTpBEo5wuCN5RBsDkKRUwuE4AqsGOIEDnOCEoWqlBNqxctFtPnfLTJ6G6tjOZnwuvMtsOwkNCGTYOeiVODD4XNr1HoQOocd2GDOieWZzApxczk6lAsxzrvo/a5Ur9UoCZx07FUukFj0WEznIVANgdtItU516fJfjEb1URuicw5OxpKWRjJU9zwuCoFQJ67WlJSW+BfIFYwSQk4dQ9D4SSZKpD5Z4vVqtLLtBcaXdXM8Xi6FfprcZiyUAs6adfwbB045yA541YI3EUZ+3WBE5l9EMVOQw6ZTXqUJZKhDCFByUCIdxXl1f395UKiYc21b8x9YZHpWdAoWOBx0UPWPMuth8RbTGabJCzunZ05LqEz25YGRFp5fiRIxyNPCjh5pp00RUCj1xKlHXjhyhOyAzsoMQfPgFB/6GfTFyDtF5Y6QGHjGVSzSnEUMly/SN9YHi+heJIyVR", 0).inputStream()).use { it.readBytes() }
}

@Composable
internal fun Eye() {
    val accent = MaterialTheme.colorScheme.primary
    Canvas(Modifier.size(112.dp, 62.dp).border(1.dp, accent.copy(alpha = .35f), RoundedCornerShape(6.dp)).padding(5.dp)) {
        val step = min(size.width / 112, size.height / 54)
        for (i in 0 until 112 * 54) {
            val mask = eye[i / 2].toInt()
            val alpha = (if (i % 2 == 0) mask ushr 4 else mask) and 15
            if (alpha > 0) drawRect(accent.copy(alpha = alpha / 15f), Offset(i % 112 * step, i / 112 * step),
                androidx.compose.ui.geometry.Size(step, step))
        }
    }
}

private val isoNames = mapOf(
    "germany" to "DE", "германия" to "DE",
    "netherlands" to "NL", "нидерланды" to "NL",
    "finland" to "FI", "финляндия" to "FI",
    "poland" to "PL", "польша" to "PL",
    "sweden" to "SE", "швеция" to "SE",
    "austria" to "AT", "австрия" to "AT",
    "france" to "FR", "франция" to "FR",
    "united kingdom" to "GB", "великобритания" to "GB",
    "uk" to "GB", "великобритания" to "GB",
    "united states" to "US", "сша" to "US",
    "usa" to "US", "сша" to "US",
    "latvia" to "LV", "латвия" to "LV",
    "lithuania" to "LT", "литва" to "LT",
    "estonia" to "EE", "эстония" to "EE",
    "turkey" to "TR", "турция" to "TR",
    "türkiye" to "TR", "турция" to "TR",
    "kazakhstan" to "KZ", "казахстан" to "KZ",
    "russia" to "RU", "россия" to "RU",
    "switzerland" to "CH", "швейцария" to "CH",
    "czechia" to "CZ", "чехия" to "CZ",
    "czech republic" to "CZ", "чехия" to "CZ",
    "spain" to "ES", "испания" to "ES",
    "italy" to "IT", "италия" to "IT",
    "moldova" to "MD", "молдова" to "MD",
    "armenia" to "AM", "армения" to "AM",
    "georgia" to "GE", "грузия" to "GE",
    "serbia" to "RS", "сербия" to "RS",
    "bulgaria" to "BG", "болгария" to "BG",
    "romania" to "RO", "румыния" to "RO",
    "hungary" to "HU", "венгрия" to "HU",
    "norway" to "NO", "норвегия" to "NO",
    "denmark" to "DK", "дания" to "DK",
    "japan" to "JP", "япония" to "JP",
    "singapore" to "SG", "сингапур" to "SG",
    "ukraine" to "UA", "украина" to "UA",
    "belarus" to "BY", "беларусь" to "BY",
    "israel" to "IL", "израиль" to "IL",
    "canada" to "CA", "канада" to "CA",
    "ireland" to "IE", "ирландия" to "IE",
    "belgium" to "BE", "бельгия" to "BE",
    "portugal" to "PT", "португалия" to "PT",
    "greece" to "GR", "греция" to "GR",
    "cyprus" to "CY", "кипр" to "CY",
    "hong kong" to "HK", "гонконг" to "HK",
    "luxembourg" to "LU", "люксембург" to "LU",
)
private fun iso(country: String) = country.trim().let { isoNames[it.lowercase()] ?: it.uppercase() }
private val codes = "AE AL AM AR AT AU AZ BA BD BE BG BH BR BY CA CH CL CN CO CY CZ DE DK EE EG ES FI FR GB GE GR HK HR HU ID IE IL IN IS IT JP KE KR KZ LI LT LU LV MA MD ME MK MX MY NG NL NO NZ PE PH PK PL PT QA RO RS RU SA SE SG SI SK TH TR TW UA US UZ VN ZA".split(" ")
private object Shield : Shape {
    override fun createOutline(size: androidx.compose.ui.geometry.Size, layoutDirection: LayoutDirection, density: Density): Outline {
        val w = size.width
        val h = size.height
        return Outline.Generic(Path().apply {
            moveTo(w/2, 0f); lineTo(w, h*.24f); lineTo(w, h*.76f); lineTo(w/2, h)
            lineTo(0f, h*.76f); lineTo(0f, h*.24f); close()
        })
    }
}
private val flags by lazy { mutableMapOf<Int, ImageBitmap>() }
@Composable
internal fun Flag(country: String) {
    val id = codes.indexOf(iso(country))
    if (id < 0) { Mono(iso(country).take(2)); return }
    val res = LocalContext.current.resources
    val image = remember(res) {
        synchronized(flags) {
            flags.getOrPut(R.raw.node_flags) {
                res.openRawResource(R.raw.node_flags).use { BitmapFactory.decodeStream(it).asImageBitmap() }
            }
        }
    }
    val accent = MaterialTheme.colorScheme.primary
    Canvas(Modifier.size(32.dp, 36.dp).border(1.dp, accent.copy(alpha = .75f), Shield)
        .padding(3.dp).clip(Shield)) {
        drawImage(image, IntOffset(id % 10 * 76 + 2, id / 10 * 52 + 2), IntSize(72, 48),
            dstSize = IntSize(size.width.roundToInt(), size.height.roundToInt()))
    }
}

private fun cityKey(country: String, city: String) = iso(country) + ":" +
    Normalizer.normalize(city, Normalizer.Form.NFD).filter(Char::isLetterOrDigit).uppercase()

private class Atlas(res: Resources) {
    private val source = res.openRawResource(R.raw.network_atlas).bufferedReader().use { JSONObject(it.readText()) }
    private fun geometry(key: String) = Path().apply {
        val lines = source.getJSONArray(key)
        for (i in 0 until lines.length()) {
            val line = lines.getJSONArray(i)
            for (p in 0 until line.length()) {
                val point = line.getJSONArray(p)
                val x = point.getDouble(0).toFloat()
                val y = -point.getDouble(1).toFloat()
                if (p == 0) moveTo(x, y) else lineTo(x, y)
            }
            if (key == "land") close()
        }
    }
    val land = geometry("land")
    val borders = geometry("borders")
    val cities = buildMap<String, Offset> {
        val places = source.getJSONArray("cities")
        for (i in 0 until places.length()) {
            val row = places.getJSONArray(i)
            val point = Offset(row.getDouble(3).toFloat(), -row.getDouble(4).toFloat())
            for (index in 1..2) putIfAbsent(cityKey(row.getString(0), row.getString(index)), point)
        }
    }
}

@Composable
internal fun NetworkMap(node: Node?, connected: Boolean) {
    val res = LocalContext.current.resources
    val atlas by produceState<Atlas?>(null, res) {
        value = withContext(Dispatchers.Default) { Atlas(res) }
    }
    val data = atlas
    val target = node?.let { data?.cities?.get(cityKey(it.country, it.city)) }
    val animated = Motion.current
    val duration = if (animated) 620 else 0
    val x by animateFloatAsState(target?.x ?: 0f, tween(duration), label = "longitude")
    val y by animateFloatAsState(target?.y ?: -12f, tween(duration), label = "latitude")
    val range by animateFloatAsState(if (target == null) 360f else if (connected) 50f else 100f,
        tween(duration), label = "map range")
    val pulse = if (connected && animated && target != null) {
        rememberInfiniteTransition(label = "node").animateFloat(0f, 1f,
            infiniteRepeatable(tween(1900, easing = LinearEasing)), label = "signal")
    } else null
    val a = MaterialTheme.colorScheme.primary
    Box(Modifier.fillMaxWidth().height(154.dp).clip(RoundedCornerShape(6.dp)).background(Color(0xff0a0e0e))) {
        Canvas(Modifier.fillMaxSize()) {
            val grid = 28.dp.toPx()
            for (i in 0..(size.width/grid).toInt())
                drawLine(a.copy(alpha=.055f), Offset(i*grid,0f), Offset(i*grid,size.height))
            for (i in 0..(size.height/grid).toInt())
                drawLine(a.copy(alpha=.055f), Offset(0f,i*grid), Offset(size.width,i*grid))
            val zoom = size.width/range
            if (data != null) {
                withTransform({
                    translate(center.x - x*zoom, center.y - y*zoom)
                    scale(zoom, zoom, Offset.Zero)
                }) {
                    drawPath(data.land, a.copy(alpha=.08f))
                    drawPath(data.land, a.copy(alpha=.45f), style=Stroke(.8.dp.toPx()/zoom))
                    drawPath(data.borders, a.copy(alpha=.24f), style=Stroke(.65.dp.toPx()/zoom))
                }
            }
            if (target != null) {
                val pin = center + (target - Offset(x,y)) * zoom
                drawCircle(a, 4.dp.toPx(), pin)
                drawCircle(a.copy(alpha=.65f), 9.dp.toPx(), pin, style=Stroke(1.dp.toPx()))
                pulse?.value?.let { t ->
                    drawCircle(a.copy(alpha=.65f*(1-t)), (10+25*t).dp.toPx(), pin, style=Stroke(1.dp.toPx()))
                }
            }
        }
        Box(Modifier.align(Alignment.TopStart).padding(10.dp)) {
            Mono(if (connected) "NET / ACTIVE" else "NET / STANDBY", if (connected) a else muted, 11)
        }
        if (node != null) Box(Modifier.align(Alignment.BottomStart).padding(10.dp)
            .background(Color(0xe6090c0d)).padding(4.dp)) {
            Mono(node.city + " / " + iso(node.country), ink, 12)
        }
    }
}
