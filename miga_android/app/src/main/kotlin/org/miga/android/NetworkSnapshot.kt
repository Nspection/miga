package org.miga.android

import android.net.ConnectivityManager
import android.net.Network

// A one-shot lookup must also work before the VPN service receives its first
// callback. The active network alone can be the VPN we need to bypass.
@Suppress("DEPRECATION")
internal fun ConnectivityManager.networkSnapshot(): Array<Network> = allNetworks
