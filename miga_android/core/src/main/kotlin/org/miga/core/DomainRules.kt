package org.miga.core

import java.net.IDN
import java.util.Locale

data class DomainRule(val id: String, val profileId: String, val pattern: String, val partitioned: Boolean = false)

object DomainNames {
    fun normalize(input: String): String {
        val value = input.trim().removeSuffix(".")
        require(value.isNotEmpty() && value.length <= 253 && !value.endsWith('.')) { "Invalid domain" }
        val ascii = try { IDN.toASCII(value, IDN.USE_STD3_ASCII_RULES).lowercase(Locale.ROOT) }
        catch (_: IllegalArgumentException) { throw IllegalArgumentException("Invalid domain") }
        require(ascii.length <= 253 && ascii.split('.').size >= 2 &&
            ascii.split('.').all { it.isNotEmpty() && it.length <= 63 }) { "Invalid domain" }
        return ascii
    }

    fun pattern(input: String): String = if (input.trim().startsWith("*."))
        "*.${normalize(input.trim().substring(2))}" else normalize(input)

    fun matches(pattern: String, domain: String): Boolean {
        val name = normalize(domain)
        return if (pattern.startsWith("*.")) {
            val suffix = pattern.substring(2)
            name == suffix || name.endsWith(".$suffix")
        } else name == pattern
    }
    fun overlap(a: String, b: String): Boolean {
        val aw = a.startsWith("*."); val bw = b.startsWith("*.")
        val an = a.removePrefix("*."); val bn = b.removePrefix("*.")
        return when {
            aw && bw -> an == bn || an.endsWith(".$bn") || bn.endsWith(".$an")
            aw -> bn == an || bn.endsWith(".$an")
            bw -> an == bn || an.endsWith(".$bn")
            else -> an == bn
        }
    }
}

class DomainRuleSet(rules: List<DomainRule>, skipConflicts: Boolean = false) {
    private val exact = HashMap<String, String>()
    private val masks = HashMap<String, String>()
    private val partitioned = rules.isNotEmpty() && rules.all { it.partitioned }
    private val ambiguous = HashSet<String>()
    fun isNotEmpty() = exact.isNotEmpty() || masks.isNotEmpty()

    init {
        require(rules.map { it.id }.toSet().size == rules.size) { "Duplicate domain rule ID" }
        // Insert parents first. A covering mask makes a same-owner child redundant.
        val seen = HashSet<String>()
        for (rule in rules.sortedBy { it.pattern.removePrefix("*.").length * 2 +
            if (it.pattern.startsWith("*.")) 0 else 1 }) {
            val pattern = rule.pattern
            require(DomainNames.pattern(pattern) == pattern) { "Noncanonical domain rule" }
            require(skipConflicts || seen.add(pattern)) { "Duplicate domain rule" }
            val name = pattern.removePrefix("*.")
            val table = if (pattern.startsWith("*.")) masks else exact
            val inherited = owner(name)
            if (inherited == rule.profileId) continue
            require(partitioned || skipConflicts || inherited == null) { "Domain rules for different profiles overlap" }
            if (table.put(name, rule.profileId) != null) ambiguous.add(pattern)
        }
    }

    fun profileFor(domain: String): String? = routeFor(domain)?.ifEmpty { null }

    // null is unruled, an empty partition explicitly blocks a disputed name.
    internal fun routeFor(domain: String): String? = if (isNotEmpty()) owner(DomainNames.normalize(domain)) else null

    private fun owner(name: String): String? {
        if (name in ambiguous) return null
        var owner = exact[name]
        if (partitioned && owner != null) return owner
        var suffix = name
        while (true) {
            masks[suffix]?.let {
                if (partitioned) return it
                if (owner != null && owner != it || ambiguous.isNotEmpty() && "*.$suffix" in ambiguous) return null
                owner = it
            }
            val dot = suffix.indexOf('.')
            if (dot < 0) return owner
            suffix = suffix.substring(dot + 1)
        }
    }
}
