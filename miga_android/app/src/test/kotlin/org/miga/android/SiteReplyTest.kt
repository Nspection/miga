package org.miga.android

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class SiteReplyTest {
    @Test fun currentStatusHasNoNestedOk() {
        val reply = JSONObject()
            .put("configured", true).put("enabled", true).put("service_active", true)
            .put("site_url", "https://miga-qa.invalid/miga/")
        assertEquals(reply, confirmedSiteReply(JSONObject().put("state", "succeeded").put("reply", reply)))
    }

    @Test fun explicitOlderOkAndFailure() {
        val reply = JSONObject().put("ok", true).put("enabled", false)
        assertEquals(reply, confirmedSiteReply(JSONObject().put("reply", reply)))
        val failed = JSONObject().put("state", "failed").put("reply", JSONObject().put("error", "nothing_to_enable"))
        assertEquals("nothing_to_enable", assertThrows(AdminCommandFailure::class.java) {
            confirmedSiteReply(failed)
        }.reason)
        assertThrows(AdminCommandFailure::class.java) {
            confirmedSiteReply(JSONObject().put("state", "accepted").put("reply", reply))
        }
    }
}
