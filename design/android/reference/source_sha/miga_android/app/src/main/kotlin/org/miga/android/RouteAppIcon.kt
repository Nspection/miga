package org.miga.android

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.background
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.Text
import androidx.compose.ui.Alignment
import androidx.compose.ui.graphics.Color
import android.graphics.drawable.Drawable
import android.widget.ImageView
import androidx.compose.foundation.layout.size
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

internal val LocalRouteIconLoader = androidx.compose.runtime.staticCompositionLocalOf<((String) -> Drawable?)?> { null }

@Composable
internal fun RouteAppIcon(packageName: String, modifier: Modifier = Modifier.size(32.dp), fallback: (@Composable () -> Unit)? = null) {
    val loader = LocalRouteIconLoader.current
    val packages = LocalContext.current.applicationContext.packageManager
    var drawable by remember(packages, packageName) { mutableStateOf<Drawable?>(null) }
    LaunchedEffect(packages, packageName, loader) {
        drawable = withContext(Dispatchers.IO) {
            try {
                if (loader == null) packages.getApplicationIcon(packageName) else loader(packageName)
            } catch (_: Exception) {
                null
            }
        }
    }
    if (drawable == null) {
        if (fallback != null) { fallback(); return }
        val letter = packageName.substringAfterLast('.').take(1).uppercase()
        val hue = Math.floorMod(packageName.hashCode(), 360).toFloat()
        Box(modifier.background(Color.hsv(hue, .68f, .58f), CircleShape), contentAlignment = Alignment.Center) {
            Text(letter, color = Color.White)
        }
        return
    }
    AndroidView(
        factory = { context ->
            ImageView(context).apply {
                scaleType = ImageView.ScaleType.FIT_CENTER
                importantForAccessibility = ImageView.IMPORTANT_FOR_ACCESSIBILITY_NO
            }
        },
        update = { view -> view.setImageDrawable(drawable ?: view.context.packageManager.defaultActivityIcon) },
        modifier = modifier,
    )
}
