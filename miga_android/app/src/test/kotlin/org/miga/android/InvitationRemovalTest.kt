package org.miga.android

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Test

class InvitationRemovalTest {
    @Test
    fun waitingRemovalsRemainVisibleAndClosedRemovalsHideOnlyTheirOwnRows() {
        val direct = JSONObject().put("id", "same").put("name", "Tablet")
        val route = JSONObject(direct.toString()).put("protocol", "miga")
        val other = JSONObject(direct.toString()).put("id", "other")
        val removal = JSONObject().put("row", route)
        assertEquals(listOf(other, route), withInvitationRemovals(listOf(other), listOf(removal)))
        assertEquals(listOf(direct, other), withInvitationRemovals(listOf(direct, route, other),
            listOf(removal.put("closed", true))))
    }
}
