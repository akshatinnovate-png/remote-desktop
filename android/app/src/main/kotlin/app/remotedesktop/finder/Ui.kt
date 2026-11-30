package app.remotedesktop.finder

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.FilterQuality
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.Font
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.TextUnit
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlin.math.hypot
import kotlin.math.max
import kotlin.math.min
import kotlin.math.pow

// PoshanSetu + ReachGrid design system, theme "poshansetu": a retro desktop OS.
// Square ink-bordered windows with hard offset shadows on a pink halftone desktop;
// Inter Tight for display, JetBrains Mono for data and controls, VT323 for OS chrome.
object Ds {
    val Ink = Color(0xFF1F1B1D)
    val Ink2 = Color(0xFF3A3236)
    val Muted = Color(0xFF6D6266)
    val Paper = Color.White
    val Win = Color(0xFFECECEC)
    val Win2 = Color(0xFFDCDCDC)
    val Pink = Color(0xFFF3879F)
    val Pink2 = Color(0xFFF6A3B7)
    val Hot = Color(0xFFE94FBF)
    val Sky = Color(0xFFD3E8FB)
    val RedA = Color(0xFFC8102E)
    val Amber = Color(0xFFF2A20C)
    val Green = Color(0xFF1F9D6B)
    val TintWarn = Color(0xFFFFE1A6)
    val TintBad = Color(0xFFFFC7CF)
    val TintOk = Color(0xFFC9F0DC)
    val TintPink = Color(0xFFFFF4FA)
    val TitleIdle = Color(0xFF4A4246)
    val BootOk = Color(0xFF8EF0B8)
    val DeskPlanet = Color(0xFF2A2024)

    val Display = FontFamily(
        Font(R.font.inter_tight_regular, FontWeight.Normal),
        Font(R.font.inter_tight_bold, FontWeight.Bold),
        Font(R.font.inter_tight_extrabold, FontWeight.ExtraBold),
    )
    val Mono = FontFamily(Font(R.font.jetbrains_mono_regular, FontWeight.Normal), Font(R.font.jetbrains_mono_bold, FontWeight.Bold))
    val Pixel = FontFamily(Font(R.font.vt323_regular))
}

@Composable
fun T(
    text: String,
    size: TextUnit = 15.sp,
    color: Color = Ds.Ink,
    weight: FontWeight = FontWeight.Normal,
    family: FontFamily = Ds.Display,
    modifier: Modifier = Modifier,
    lineHeight: TextUnit = TextUnit.Unspecified,
    letterSpacing: TextUnit = TextUnit.Unspecified,
) = Text(text, modifier, color = color, fontSize = size, fontWeight = weight, fontFamily = family, lineHeight = lineHeight, letterSpacing = letterSpacing)

@Composable
fun Kicker(text: String, color: Color = Ds.Muted) = T(text.uppercase(), 10.5.sp, color, family = Ds.Mono, letterSpacing = 1.2.sp)

/** Hard offset shadow, as in the design system (never blurred). */
fun Modifier.hardShadow(offset: Dp = 4.dp, color: Color = Ds.Ink) = drawBehind {
    val o = offset.toPx()
    drawRect(color, topLeft = Offset(o, o), size = size)
}

/** A window: ink title bar (VT323, a file-name-like title), grey body, 2dp ink border, hard shadow. */
@Composable
fun Win(title: String, modifier: Modifier = Modifier, focused: Boolean = false, tag: String? = null, content: @Composable ColumnScope.() -> Unit) {
    Column(
        modifier
            .fillMaxWidth()
            .hardShadow(if (focused) 6.dp else 4.dp)
            .background(Ds.Win)
            .border(2.dp, Ds.Ink),
    ) {
        Row(
            Modifier.fillMaxWidth().height(30.dp).background(if (focused) Ds.Ink else Ds.TitleIdle).padding(start = 10.dp, end = 8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            T(title, 22.sp, Color.White, family = Ds.Pixel, modifier = Modifier.weight(1f))
            if (tag != null) T(tag, 10.sp, Color.White.copy(alpha = 0.75f), family = Ds.Mono)
        }
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) { content() }
    }
}

enum class BtnKind { Ink, Ghost, Hot, Danger }

@Composable
fun Btn(text: String, modifier: Modifier = Modifier, kind: BtnKind = BtnKind.Ink, enabled: Boolean = true, big: Boolean = false, onClick: () -> Unit) {
    val interaction = remember { MutableInteractionSource() }
    val pressed by interaction.collectIsPressedAsState()
    val bg = when (kind) {
        BtnKind.Ink -> Ds.Ink
        BtnKind.Ghost -> Ds.Paper
        BtnKind.Hot -> Ds.Hot
        BtnKind.Danger -> Ds.RedA
    }
    val fg = when (kind) {
        BtnKind.Ink, BtnKind.Danger -> Color.White
        else -> Ds.Ink
    }
    val shadow = kind == BtnKind.Hot || big
    Box(
        modifier
            .offset(if (pressed) 2.dp else 0.dp, if (pressed) 2.dp else 0.dp)
            .then(if (shadow && !pressed) Modifier.hardShadow(if (big) 4.dp else 3.dp) else Modifier)
            .background(if (enabled) bg else bg.copy(alpha = 0.4f))
            .border(2.dp, Ds.Ink)
            .clickable(interaction, null, enabled = enabled, onClick = onClick)
            .padding(horizontal = 14.dp, vertical = if (big) 14.dp else 10.dp),
        contentAlignment = Alignment.Center,
    ) {
        if (big) T(text, 19.sp, fg, FontWeight.ExtraBold) else T(text, 13.sp, fg, family = Ds.Mono)
    }
}

@Composable
fun Tag(text: String, bg: Color = Ds.Paper, fg: Color = Ds.Ink) {
    Box(Modifier.background(bg).border(1.dp, Ds.Ink).padding(horizontal = 6.dp, vertical = 1.dp)) {
        T(text, 10.5.sp, fg, family = Ds.Mono)
    }
}

/** Square on/off switch: ink knob on paper, hot when on. */
@Composable
fun Switch(on: Boolean, onChange: (Boolean) -> Unit) {
    Box(
        Modifier.size(54.dp, 30.dp).background(if (on) Ds.Hot else Ds.Paper).border(2.dp, Ds.Ink).clickable { onChange(!on) }.padding(2.dp),
        contentAlignment = if (on) Alignment.CenterEnd else Alignment.CenterStart,
    ) { Box(Modifier.size(22.dp).background(Ds.Ink)) }
}

@Composable
fun ToggleRow(title: String, why: String, on: Boolean, onChange: (Boolean) -> Unit) {
    Row(verticalAlignment = Alignment.CenterVertically) {
        Column(Modifier.weight(1f)) {
            T(title, 15.sp, weight = FontWeight.Bold)
            T(why, 12.5.sp, Ds.Muted, lineHeight = 17.sp)
        }
        Spacer(Modifier.width(12.dp))
        Switch(on, onChange)
    }
}

@Composable
fun Field(label: String, value: String, placeholder: String = "", type: KeyboardType = KeyboardType.Text, big: Boolean = false, onChange: (String) -> Unit) {
    Column(verticalArrangement = Arrangement.spacedBy(5.dp)) {
        Kicker(label, Ds.Ink2)
        Box(Modifier.fillMaxWidth().background(Ds.Paper).border(2.dp, Ds.Ink).padding(horizontal = 12.dp, vertical = if (big) 12.dp else 10.dp)) {
            if (value.isEmpty()) T(placeholder, if (big) 20.sp else 16.sp, Ds.Muted)
            BasicTextField(
                value = value,
                onValueChange = onChange,
                singleLine = true,
                keyboardOptions = KeyboardOptions(keyboardType = type),
                textStyle = TextStyle(fontFamily = Ds.Display, fontSize = if (big) 20.sp else 16.sp, color = Ds.Ink),
                cursorBrush = SolidColor(Ds.Hot),
                modifier = Modifier.fillMaxWidth(),
            )
        }
    }
}

@Composable
fun Callout(text: String) {
    Row(Modifier.fillMaxWidth().height(IntrinsicSize.Min).hardShadow().background(Ds.TintPink).border(2.dp, Ds.Ink)) {
        Box(Modifier.width(6.dp).fillMaxHeight().background(Ds.Hot))
        T(text, 13.5.sp, modifier = Modifier.padding(10.dp), lineHeight = 19.sp)
    }
}

@Composable
fun PixelIcon(res: Int, size: Dp = 24.dp, modifier: Modifier = Modifier) =
    Image(painterResource(res), null, modifier.size(size), filterQuality = FilterQuality.None)

/** The desktop: pink field with halftone "planets" on a 7dp dot grid and a few pixel stars. */
@Composable
fun Desk(modifier: Modifier = Modifier) {
    Canvas(modifier.fillMaxSize()) {
        drawRect(Ds.Pink)
        val w = size.width
        val h = size.height
        val m = max(w, h)
        val cell = 7.dp.toPx()
        val blobs = listOf(Triple(w * 0.9f, h * 0.95f, m * 0.42f), Triple(w * 0.06f, h * 1.1f, m * 0.3f), Triple(w * 0.5f, -h * 0.25f, m * 0.22f))
        var y = cell / 2
        while (y < h) {
            var x = cell / 2
            while (x < w) {
                var v = 0f
                for ((bx, by, r) in blobs) {
                    val d = hypot(x - bx, y - by) / r
                    if (d < 1f) v = max(v, (1f - d).toDouble().pow(0.9).toFloat())
                }
                if (v > 0.02f) drawCircle(Ds.DeskPlanet, min(cell * 0.62f, cell * 0.09f + v * cell * 0.75f), Offset(x, y))
                else drawCircle(Ds.DeskPlanet.copy(alpha = 0.28f), cell * 0.08f, Offset(x, y))
                x += cell
            }
            y += cell
        }
        var seed = 7L
        fun rnd(): Float {
            seed = (seed * 16807) % 2147483647
            return seed / 2147483647f
        }
        repeat(70) {
            val px = rnd() * w
            val py = rnd() * h * 0.75f
            val pr = if (rnd() < 0.2f) 3.dp.toPx() else 1.8.dp.toPx()
            drawRect(Ds.DeskPlanet, Offset(px, py), Size(pr, pr))
        }
    }
}

/** Ink header bar with the hot brand mark. */
@Composable
fun PhoneBar(title: String, right: @Composable () -> Unit = {}) {
    Row(
        Modifier.fillMaxWidth().background(Ds.Ink).padding(horizontal = 12.dp, vertical = 10.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Box(Modifier.size(14.dp).hardShadow(3.dp, Ds.Pink).background(Ds.Hot))
        Spacer(Modifier.width(10.dp))
        T(title.uppercase(), 24.sp, Color.White, family = Ds.Pixel, modifier = Modifier.weight(1f))
        right()
    }
}

@Composable
fun NetPill(text: String, color: Color = Color.White, onClick: (() -> Unit)? = null) {
    Box(Modifier.border(2.dp, color).then(if (onClick != null) Modifier.clickable(onClick = onClick) else Modifier).padding(horizontal = 8.dp, vertical = 3.dp)) {
        T(text, 12.sp, color, family = Ds.Mono)
    }
}

/** Bottom dock: square pixel-icon tiles; the open one is on pink-2 with an ink bar. */
@Composable
fun Dock(items: List<Pair<String, Int>>, selected: Int, onSelect: (Int) -> Unit) {
    Row(Modifier.fillMaxWidth().background(Ds.Paper).drawBehind { drawRect(Ds.Ink, size = Size(size.width, 2.dp.toPx())) }) {
        items.forEachIndexed { i, (label, icon) ->
            val on = i == selected
            Column(
                Modifier.weight(1f).background(if (on) Ds.Pink2 else Ds.Paper).clickable { onSelect(i) }.padding(top = 8.dp, bottom = 6.dp),
                horizontalAlignment = Alignment.CenterHorizontally,
            ) {
                Box(
                    Modifier.size(40.dp, 36.dp).then(if (on) Modifier.hardShadow(2.dp) else Modifier).background(if (on) Ds.Paper else Ds.Win).border(2.dp, Ds.Ink),
                    contentAlignment = Alignment.Center,
                ) { PixelIcon(icon, 26.dp) }
                Spacer(Modifier.height(3.dp))
                T(label, 10.5.sp, weight = if (on) FontWeight.Bold else FontWeight.Normal, family = Ds.Mono)
                Box(Modifier.padding(top = 2.dp).size(18.dp, 3.dp).background(if (on) Ds.Ink else Color.Transparent))
            }
        }
    }
}

/** A row in a list window: title, sub-line, and optional trailing content. */
@Composable
fun ListRow(title: String, sub: String = "", dot: Color? = null, trailing: @Composable () -> Unit = {}) {
    Row(Modifier.fillMaxWidth().background(Ds.Paper).border(1.5.dp, Ds.Ink).padding(10.dp), verticalAlignment = Alignment.CenterVertically) {
        if (dot != null) {
            Box(Modifier.size(10.dp).background(dot).border(1.dp, Ds.Ink))
            Spacer(Modifier.width(10.dp))
        }
        Column(Modifier.weight(1f)) {
            T(title, 15.sp, weight = FontWeight.Bold)
            if (sub.isNotEmpty()) T(sub, 12.sp, Ds.Muted, lineHeight = 16.sp)
        }
        trailing()
    }
}
