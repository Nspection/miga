package org.miga.android

/**
 * The canonical model behind the committed golden fixtures (named-lists-v1.json,
 * lists-android-document.b64, lists-android-store.b64, lists-windows-config.json).
 * Keep it ASCII-only so the generated documents stay byte-stable.
 */
internal object RoutingListsGoldenFixture {
    const val FIRST = "11111111-1111-4111-8111-111111111111"
    const val SECOND = "22222222-2222-4222-8222-222222222222"
    const val THIRD = "33333333-3333-4333-8333-333333333333"
    const val FIRST_SECRET = "c0000000-0000-4000-8000-000000000001"
    const val SECOND_SECRET = "c0000000-0000-4000-8000-000000000002"
    const val THIRD_SECRET = "c0000000-0000-4000-8000-000000000003"
    const val WORK = "a0000000-0000-4000-8000-000000000001"
    const val DRAFT = "a0000000-0000-4000-8000-000000000002"
    const val UNSERVED = "a0000000-0000-4000-8000-000000000003"
    const val ORDINARY_IPV4 = "b0000000-0000-4000-8000-000000000001"
    const val ORDINARY_DOMAIN = "b0000000-0000-4000-8000-000000000002"

    fun saved(): SavedSettings = SavedSettings(
        profiles = listOf(
            ServerProfile(FIRST, "Amsterdam", "8.8.8.8", 12000, 12000, FIRST_SECRET),
            ServerProfile(SECOND, "Berlin", "9.9.9.9", 12000, 12000, SECOND_SECRET),
            ServerProfile(THIRD, "Tokyo", "1.1.1.1", 12000, 12000, THIRD_SECRET),
        ),
        activeProfileId = FIRST,
        assignments = mapOf("org.example.legacy" to FIRST),
        ipv4Rules = listOf(SavedIpv4Rule(ORDINARY_IPV4, FIRST, "8.8.4.4")),
        domainRules = listOf(SavedDomainRule(ORDINARY_DOMAIN, SECOND, "legacy.example")),
    )

    fun library(): RoutingLists = RoutingLists(
        schemaVersion = 1,
        mode = RoutesMode.LISTS,
        seeded = true,
        lists = listOf(
            NamedList(
                id = WORK, name = "openai-work", serverId = FIRST, enabled = true,
                entries = ListEntries(
                    apps = listOf("com.openai.chatgpt"),
                    ipv4 = listOf("104.18.32.0-104.18.32.255"),
                    ipv6 = listOf("2001:db8::/32"),
                    domains = listOf("openai.com", "*.oaistatic.com"),
                ),
            ),
            NamedList(
                id = DRAFT, name = "berlin-draft", serverId = SECOND, enabled = false,
                entries = ListEntries(
                    apps = listOf("org.example.berlin"),
                    ipv4 = listOf("9.9.9.9"),
                    domains = listOf("example.org"),
                ),
            ),
            NamedList(
                id = UNSERVED, name = "later", enabled = false,
                entries = ListEntries(ipv6 = listOf("::1"), domains = listOf("example.net")),
            ),
        ),
        ordinary = saved().ordinaryRoutes(),
    )

    fun compiledDocument(): SavedSettings =
        saved().withCompiledRoutes(RoutingListsCompiler.compile(saved(), library()))
}
