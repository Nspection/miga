package org.miga.android

/** Test fixture: a published AppliedState always carries a handle whose settings own the source. */
internal fun testHandle(settings: SavedSettings, lists: RoutingLists?, generation: Long = 1L): SessionHandle =
    SessionHandle(SessionSettings(emptyMap(), emptyMap(), source = settings, routingLists = lists), generation)

internal fun testApplied(settings: SavedSettings, lists: RoutingLists?, at: Long,
                         generation: Long = 1L): AppliedState =
    AppliedState(testHandle(settings, lists, generation), at)
