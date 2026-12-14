package org.miga.android

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class CatalogPortalTest {
    private val owner = "https://owner.example.org"

    @Test fun mirrorsAndInvalidSeedsDoNotChangeCatalog() {
        val mirror = RuleCatalog.portalOrigin(null, false, owner)
        assertNull(mirror)
        assertEquals("https://miga.exzod.dev", RuleCatalog.resolveSource(null, mirror))
        assertNull(RuleCatalog.portalOrigin(null, true, "http://owner.example.org"))
        assertNull(RuleCatalog.portalOrigin(null, true, "$owner/path"))
    }

    @Test fun personalizedDefaultSurvivesSharedUpgradeAndRespectsManualChoice() {
        val portal = RuleCatalog.portalOrigin(null, true, "https://OWNER.example.org:443/")
        assertEquals(owner, portal)
        assertEquals(owner, RuleCatalog.resolveSource(null, portal))
        assertEquals(owner, RuleCatalog.portalOrigin(portal, false, "https://shared.example.org"))
        assertEquals(owner, RuleCatalog.portalOrigin(portal, true, "https://other.example.org"))
        assertEquals("https://manual.example.org/rules",
            RuleCatalog.resolveSource("https://manual.example.org/rules", portal))
    }
}
