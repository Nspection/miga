package org.miga.android

import android.content.Context
import org.json.JSONArray
import org.json.JSONObject
import org.w3c.dom.Element
import org.w3c.dom.Node
import org.xml.sax.InputSource
import org.xml.sax.SAXException
import org.xml.sax.helpers.DefaultHandler
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.io.StringReader
import java.nio.ByteBuffer
import java.nio.file.Files
import java.nio.file.LinkOption.NOFOLLOW_LINKS
import java.nio.file.NoSuchFileException
import java.nio.file.Path
import java.nio.file.StandardCopyOption.ATOMIC_MOVE
import java.nio.file.StandardCopyOption.REPLACE_EXISTING
import java.nio.file.StandardOpenOption.READ
import java.nio.file.attribute.BasicFileAttributes
import java.security.MessageDigest
import java.util.Base64
import java.util.UUID
import javax.xml.parsers.DocumentBuilderFactory

internal interface VpsDirectoryState {
    fun read(): Map<String, Any>?
    fun update(change: (MutableMap<String, Any>) -> Unit): Boolean
}

internal class VpsDirectoryStore(private val primary: Path, private val known: Path,
                                 private val beforeReplace: (Path) -> Unit = {}) : VpsDirectoryState {
    constructor(context: Context) : this(
        File(context.applicationInfo.dataDir, "shared_prefs/vps_directory.xml").toPath(),
        File(context.filesDir, "vps-directory-known").toPath()
    )

    private val backup = primary.resolveSibling(primary.fileName.toString() + ".bak")

    override fun read(): Map<String, Any>? = access { snapshot().values }

    fun prepareAdministration(): Set<String>? = access {
        val before = snapshot()
        val removed = checkNotNull(before.values.removedAdministrationIds())
        if (!before.hasPrimary && !before.hasBackup) {
            writeBytes(primary, encode(before.values))
            writeWitness(removed)
        } else {
            for (parent in setOf(primary.parent, known.parent)) {
                val probe = Files.createTempFile(parent, "vps-directory-", ".tmp")
                Files.delete(probe)
            }
        }
        removed
    }

    override fun update(change: (MutableMap<String, Any>) -> Unit): Boolean = access {
        val before = snapshot()
        val oldRemoved = checkNotNull(before.values.removedAdministrationIds())
        val after = before.values.toMutableMap()
        change(after)
        val newRemoved = checkNotNull(after.removedAdministrationIds())
        if (after != before.values) {
            if (oldRemoved != newRemoved) after["administration_directory_revision"] = UUID.randomUUID().toString()
            val previousXml = before.xml ?: encode(before.values)
            val nextXml = encode(after)
            if (!before.hasPrimary && !before.hasBackup) writeBytes(primary, previousXml)
            // Finish recovery before changing either of the images named by a pending transition.
            writeWitness(oldRemoved)
            if (before.hasBackup) {
                if (!before.hasPrimary) writeBytes(primary, previousXml)
                Files.delete(backup)
            }
            if (oldRemoved != newRemoved) {
                writeTransition(Revision(fingerprint(previousXml), oldRemoved), Revision(fingerprint(nextXml), newRemoved))
            }
            writeBytes(primary, nextXml)
            if (oldRemoved != newRemoved) access { writeWitness(newRemoved) }
        }
        true
    } == true

    private data class Snapshot(val values: Map<String, Any>, val hasPrimary: Boolean, val hasBackup: Boolean,
                                val xml: ByteArray? = null)
    private data class Image(val values: Map<String, Any>, val xml: ByteArray)
    private data class Revision(val digest: String, val removed: Set<String>)
    private data class Transition(val previous: Revision, val next: Revision)
    private data class Witness(val removed: Set<String>?, val transition: Transition? = null)

    private fun snapshot(): Snapshot {
        val witness = readWitness()
        val (main, previous) = try {
            attributes(primary.parent)?.let { check(it.isDirectory) }
            attributes(primary) to attributes(backup)
        } catch (error: IOException) {
            rememberEstablishedDirectory()
            throw error
        } catch (error: IllegalStateException) {
            rememberEstablishedDirectory()
            throw error
        } catch (error: SecurityException) {
            rememberEstablishedDirectory()
            throw error
        }
        if (main == null && previous == null) {
            check(witness == null)
            return Snapshot(emptyMap(), false, false)
        }
        rememberEstablishedDirectory()
        val current = main?.let { readXml(primary, it) }
        val saved = previous?.let { readXml(backup, it) }
        check(current == null || saved == null || current.values == saved.values)
        val image = current ?: checkNotNull(saved)
        val removed = image.values.removedAdministrationIds()
        val transition = witness?.transition
        if (transition != null) {
            // An interrupted atomic replacement can have left either exact primary image.
            checkNotNull(current)
            val digest = fingerprint(image.xml)
            val committed = listOf(transition.previous, transition.next).singleOrNull { it.digest == digest }
            check(committed != null && removed == committed.removed)
            access { writeWitness(committed.removed) }
            return Snapshot(image.values, true, previous != null, image.xml)
        }
        if (current == null && witness != null) check(removed != null && removed == witness.removed)
        // An out-of-date copy must not remove exclusions from a state already witnessed here.
        if (removed != null && witness?.removed != null) check(removed.containsAll(witness.removed))
        if (removed != null && removed != witness?.removed) writeWitness(removed)
        return Snapshot(image.values, main != null, previous != null, image.xml)
    }

    private fun rememberEstablishedDirectory() {
        val marker = attributes(known)
        if (marker != null) {
            check(marker.isRegularFile)
            return
        }
        Files.createDirectories(known.parent)
        Files.createFile(known)
    }

    private fun readWitness(): Witness? {
        val marker = attributes(known) ?: return null
        val data = readText(known, marker)
        if (data.isEmpty()) return Witness(null)
        if (data.startsWith("{")) {
            val record = JSONObject(data)
            check(record.getInt("version") == 2)
            val previous = readRevision(record.getJSONObject("previous"))
            val next = readRevision(record.getJSONObject("next"))
            check(previous.digest != next.digest && previous.removed != next.removed)
            return Witness(null, Transition(previous, next))
        }
        val values = data.lineSequence().toList()
        check(values.firstOrNull() == "1")
        return Witness(checkNotNull(mapOf(removedAdminProfilesKey to values.drop(1).toSet()).removedAdministrationIds()))
    }

    private fun writeWitness(removed: Set<String>) {
        if (readWitness()?.removed == removed) return
        val text = (listOf("1") + removed.sorted()).joinToString("\n").encodeToByteArray()
        writeBytes(known, text)
    }

    private fun readRevision(record: JSONObject): Revision {
        val digest = record.getString("sha256")
        check(digest.matches(Regex("[A-Za-z0-9_-]{43}")))
        val items = record.getJSONArray("removed")
        val removed = (0 until items.length()).map { items.getString(it) }.toSet()
        checkNotNull(mapOf(removedAdminProfilesKey to removed).removedAdministrationIds())
        return Revision(digest, removed)
    }

    private fun writeTransition(previous: Revision, next: Revision) {
        fun Revision.json() = JSONObject().put("sha256", digest).put("removed", JSONArray(removed.sorted()))
        val record = JSONObject().put("version", 2).put("previous", previous.json()).put("next", next.json())
        writeBytes(known, record.toString().encodeToByteArray())
    }

    private fun fingerprint(bytes: ByteArray): String = Base64.getUrlEncoder().withoutPadding()
        .encodeToString(MessageDigest.getInstance("SHA-256").digest(bytes))

    private fun readText(path: Path, attributes: BasicFileAttributes): String {
        check(attributes.isRegularFile && attributes.size() in 0..MAX_DOCUMENT.toLong())
        val data = ByteBuffer.allocate(attributes.size().toInt() + 1)
        Files.newByteChannel(path, setOf(READ, NOFOLLOW_LINKS)).use { channel ->
            while (data.hasRemaining() && channel.read(data) != -1) { }
            check(data.position().toLong() == attributes.size())
        }
        data.flip()
        return Charsets.UTF_8.newDecoder().decode(data).toString()
    }

    private fun readXml(path: Path, attributes: BasicFileAttributes): Image {
        val xml = readText(path, attributes)
        check("<!DOCTYPE" !in xml)
        val builder = DocumentBuilderFactory.newInstance().newDocumentBuilder()
        builder.setEntityResolver { _, _ -> throw SAXException("Unexpected XML entity") }
        builder.setErrorHandler(object : DefaultHandler() {
            override fun error(e: org.xml.sax.SAXParseException) { throw e }
            override fun fatalError(e: org.xml.sax.SAXParseException) { throw e }
        })
        val root = builder.parse(InputSource(StringReader(xml))).documentElement
        check(root.tagName == "map")
        val values = buildMap<String, Any> {
            for (element in root.entries()) {
                val key = element.getAttribute("name")
                check(element.hasAttribute("name") && key !in this)
                val value: Any = when (element.tagName) {
                    "string" -> element.text()
                    "set" -> element.entries().map { entry ->
                        check(entry.tagName == "string")
                        entry.text()
                    }.toSet()
                    "boolean" -> element.getAttribute("value").toBooleanStrict()
                    "int" -> element.getAttribute("value").toInt()
                    "long" -> element.getAttribute("value").toLong()
                    "float" -> element.getAttribute("value").toFloat()
                    else -> error("Unknown preference type")
                }
                put(key, value)
            }
        }
        return Image(values, xml.encodeToByteArray())
    }

    private fun encode(values: Map<String, Any>): ByteArray =
        buildString {
            append("<?xml version=\"1.0\" encoding=\"UTF-8\"?><map>")
            for ((key, value) in values) {
                val name = escapeXml(key)
                when (value) {
                    is String -> append("<string name=\"$name\">${escapeXml(value)}</string>")
                    is Set<*> -> {
                        append("<set name=\"$name\">")
                        value.forEach { append("<string>${escapeXml(it as String)}</string>") }
                        append("</set>")
                    }
                    is Boolean -> append("<boolean name=\"$name\" value=\"$value\" />")
                    is Int -> append("<int name=\"$name\" value=\"$value\" />")
                    is Long -> append("<long name=\"$name\" value=\"$value\" />")
                    is Float -> append("<float name=\"$name\" value=\"$value\" />")
                    else -> error("Unsupported preference type")
                }
            }
            append("</map>")
        }.encodeToByteArray(throwOnInvalidSequence = true)

    private fun writeBytes(path: Path, bytes: ByteArray) {
        check(bytes.size <= MAX_DOCUMENT)
        Files.createDirectories(path.parent)
        val temporary = Files.createTempFile(path.parent, "vps-directory-", ".tmp")
        try {
            FileOutputStream(temporary.toFile()).use { output ->
                output.write(bytes)
                output.fd.sync()
            }
            beforeReplace(path)
            Files.move(temporary, path, ATOMIC_MOVE, REPLACE_EXISTING)
        } finally { runCatching { Files.deleteIfExists(temporary) } }
    }

    private fun attributes(path: Path): BasicFileAttributes? = try {
        Files.readAttributes(path, BasicFileAttributes::class.java, NOFOLLOW_LINKS)
    } catch (_: NoSuchFileException) { null }

    private fun Element.entries(): List<Element> = (0 until childNodes.length).mapNotNull { index ->
        val child = childNodes.item(index)
        when (child.nodeType) {
            Node.ELEMENT_NODE -> child as Element
            Node.TEXT_NODE, Node.CDATA_SECTION_NODE -> null.also { check(child.nodeValue.isBlank()) }
            Node.COMMENT_NODE -> null
            else -> error("Unexpected XML")
        }
    }

    private fun Element.text(): String {
        check((0 until childNodes.length).none { childNodes.item(it).nodeType == Node.ELEMENT_NODE })
        return textContent
    }

    private fun escapeXml(text: String): String = buildString {
        for (char in text) append(when (char) {
            '&' -> "&amp;"
            '<' -> "&lt;"
            '>' -> "&gt;"
            '"' -> "&quot;"
            '\n' -> "&#10;"
            '\r' -> "&#13;"
            '\t' -> "&#9;"
            else -> {
                check(char >= ' ' && char != '\uFFFE' && char != '\uFFFF')
                char.toString()
            }
        })
    }

    private inline fun <T> access(action: () -> T): T? = synchronized(lock) {
        try { action() }
        catch (_: IOException) { null }
        catch (_: SecurityException) { null }
        catch (_: IllegalArgumentException) { null }
        catch (_: IllegalStateException) { null }
        catch (_: SAXException) { null }
        catch (_: org.json.JSONException) { null }
        catch (_: javax.xml.parsers.ParserConfigurationException) { null }
    }

    private companion object {
        const val MAX_DOCUMENT = 4 * 1024 * 1024
        val lock = Any()
    }
}

internal fun VpsDirectoryStore.prepareInvitation(qr: ServerQr): Set<String>? =
    if (qr.needsClaim || qr.deviceBound) requireAdministrationExclusions(prepareAdministration()) else null
