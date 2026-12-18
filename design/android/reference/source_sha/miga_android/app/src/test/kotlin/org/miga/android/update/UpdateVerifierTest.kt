package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Test
import org.junit.Assert.assertThrows

class UpdateVerifierTest {
    private val now = UpdateFixture.NOW

    private fun expect(code: String, block: () -> Unit) {
        val error = assertThrows(UpdateException::class.java) { block() }
        assertEquals(code, error.code)
    }

    @Test
    fun acceptsValidManifest() {
        val fixture = ManifestFixture()
        val result = verifierForTests().verify(fixture.build(), UpdateFixture.installed(), lastSequence = 1, nowSeconds = now)
        assertEquals(25, result.release.versionCode)
        assertEquals("1.3.19-qa", result.release.versionName)
        assertEquals(UpdateFixture.SIGNER, result.release.signerSha256)
        assertEquals(2, result.payload.sequence)
        assertEquals(UpdateFixture.KEY_ID, result.payload.keyId)
        assertEquals(64, result.manifestSha256.length)
    }

    @Test
    fun rejectsUnknownKey() {
        val fixture = ManifestFixture(keyId = "miga-unknown-key")
        expect(UpdateCodes.KEY_UNKNOWN) {
            verifierForTests().verify(fixture.build(), UpdateFixture.installed(), 1, now)
        }
    }

    @Test
    fun rejectsTamperedPayload() {
        val fixture = ManifestFixture()
        val original = fixture.payloadBytes()
        val envelope = fixture.envelope(original)
        val tampered = String(original, Charsets.UTF_8).replace("\"version_code\":25", "\"version_code\":26")
        val replaced = String(envelope, Charsets.UTF_8).replace(
            UpdateFixture.base64(original),
            UpdateFixture.base64(tampered.toByteArray()),
        )
        expect(UpdateCodes.SIG_INVALID) {
            verifierForTests().verify(replaced.toByteArray(), UpdateFixture.installed(), 1, now)
        }
    }

    @Test
    fun rejectsSignatureFromAnotherKey() {
        val fixture = ManifestFixture()
        val envelope = fixture.envelope(fixture.payloadBytes(), UpdateFixture.rotationKeyPair, UpdateFixture.KEY_ID)
        expect(UpdateCodes.SIG_INVALID) { verifierForTests().verify(envelope, UpdateFixture.installed(), 1, now) }
    }

    @Test
    fun rejectsP1363Signature() {
        val fixture = ManifestFixture()
        val raw = ByteArray(64) { it.toByte() }
        val envelope = fixture.envelopeOf(
            fixture.payloadBytes(),
            listOf(Triple("ES256-DER", UpdateFixture.KEY_ID, raw)),
        )
        expect(UpdateCodes.SIG_INVALID) { verifierForTests().verify(envelope, UpdateFixture.installed(), 1, now) }
    }

    @Test
    fun rejectsNonCanonicalPayloadEvenWhenSigned() {
        val fixture = ManifestFixture()
        val canonical = String(fixture.payloadBytes(), Charsets.UTF_8)
        val pretty = canonical.replace(",", ", ").replace(":{", ": {")
        val signature = UpdateFixture.sign(pretty.toByteArray())
        val envelope = fixture.envelopeOf(
            pretty.toByteArray(),
            listOf(Triple("ES256-DER", UpdateFixture.KEY_ID, signature)),
        )
        expect(UpdateCodes.CANONICAL) { verifierForTests().verify(envelope, UpdateFixture.installed(), 1, now) }
    }

    @Test
    fun rejectsDuplicateJsonKey() {
        val fixture = ManifestFixture()
        val canonical = String(fixture.payloadBytes(), Charsets.UTF_8)
        val duplicated = canonical.replace("\"schema\":2", "\"schema\":2,\"schema\":2")
        val signature = UpdateFixture.sign(duplicated.toByteArray())
        val envelope = fixture.envelopeOf(
            duplicated.toByteArray(),
            listOf(Triple("ES256-DER", UpdateFixture.KEY_ID, signature)),
        )
        expect(UpdateCodes.SCHEMA) { verifierForTests().verify(envelope, UpdateFixture.installed(), 1, now) }
    }

    @Test
    fun rejectsUnsupportedEnvelopeSchema() {
        val fixture = ManifestFixture()
        val text = String(fixture.build(), Charsets.UTF_8).replace("\"schema\":1", "\"schema\":2")
        expect(UpdateCodes.ENVELOPE) {
            verifierForTests().verify(text.toByteArray(), UpdateFixture.installed(), 1, now)
        }
    }

    @Test
    fun rejectsOversizedEnvelope() {
        val huge = ByteArray(UpdateManifestParser.MAX_ENVELOPE_BYTES + 1) { 'x'.code.toByte() }
        expect(UpdateCodes.ENVELOPE) { verifierForTests().verify(huge, UpdateFixture.installed(), 1, now) }
    }

    @Test
    fun rejectsWhitespaceInsideBase64() {
        val fixture = ManifestFixture()
        val payload = UpdateFixture.base64(fixture.payloadBytes())
        val broken = payload.substring(0, 8) + " " + payload.substring(8)
        val signature = UpdateFixture.sign(fixture.payloadBytes())
        val text = "{\"payload\":\"$broken\",\"schema\":1,\"signatures\":[{\"alg\":\"ES256-DER\"," +
            "\"key_id\":\"${UpdateFixture.KEY_ID}\",\"sig\":\"${UpdateFixture.base64(signature)}\"}]}"
        expect(UpdateCodes.BASE64) {
            verifierForTests().verify(text.toByteArray(), UpdateFixture.installed(), 1, now)
        }
    }

    @Test
    fun rejectsReplayOfOldSequence() {
        expect(UpdateCodes.SEQUENCE) {
            verifierForTests().verify(ManifestFixture(sequence = 2).build(), UpdateFixture.installed(), 3, now)
        }
    }

    @Test
    fun rejectsEqualSequenceWithUnknownSavedHash() {
        expect(UpdateCodes.SEQUENCE_CONFLICT) {
            verifierForTests().verify(ManifestFixture(sequence = 2).build(), UpdateFixture.installed(), 2, now)
        }
    }

    @Test
    fun rejectsExpiredManifest() {
        val fixture = ManifestFixture(notBefore = now - 90_000, notAfter = now - 3_600, generatedAt = now - 90_000)
        expect(UpdateCodes.EXPIRED) { verifierForTests().verify(fixture.build(), UpdateFixture.installed(), 0, now) }
    }

    @Test
    fun rejectsNotYetValidManifest() {
        val fixture = ManifestFixture(notBefore = now + 3_600, notAfter = now + 90_000, generatedAt = now + 3_600)
        expect(UpdateCodes.NOT_YET) { verifierForTests().verify(fixture.build(), UpdateFixture.installed(), 0, now) }
    }

    @Test
    fun rejectsManifestGeneratedInTheFuture() {
        val fixture = ManifestFixture(generatedAt = now + 7_200, notBefore = now, notAfter = now + 86_400)
        expect(UpdateCodes.NOT_YET) { verifierForTests().verify(fixture.build(), UpdateFixture.installed(), 0, now) }
    }

    @Test
    fun rejectsWrongChannel() {
        expect(UpdateCodes.CHANNEL) {
            verifierForTests().verify(ManifestFixture(channel = "stable").build(), UpdateFixture.installed(), 0, now)
        }
    }

    @Test
    fun rejectsUnknownPayloadField() {
        val fixture = ManifestFixture(extraFields = mapOf("injected" to JString("x")))
        expect(UpdateCodes.SCHEMA) { verifierForTests().verify(fixture.build(), UpdateFixture.installed(), 0, now) }
    }

    @Test
    fun rejectsForeignProduct() {
        expect(UpdateCodes.SCHEMA) {
            verifierForTests().verify(ManifestFixture(product = "other").build(), UpdateFixture.installed(), 0, now)
        }
    }

    @Test
    fun rejectsDowngrade() {
        expect(UpdateCodes.DOWNGRADE) {
            verifierForTests().verify(ManifestFixture(versionCode = 24).build(), UpdateFixture.installed(), 0, now)
        }
    }

    @Test
    fun rejectsVersionBelowMinSupported() {
        val fixture = ManifestFixture(minSupportedCode = 30)
        expect(UpdateCodes.APPLICABILITY) { verifierForTests().verify(fixture.build(), UpdateFixture.installed(), 0, now) }
    }

    @Test
    fun rejectsTooHighMinSdk() {
        expect(UpdateCodes.APPLICABILITY) {
            verifierForTests().verify(ManifestFixture(minSdk = 35).build(), UpdateFixture.installed(), 0, now)
        }
    }

    @Test
    fun rejectsForeignSigner() {
        val fixture = ManifestFixture(signerSha256 = UpdateFixture.OTHER_SIGNER)
        expect(UpdateCodes.APK_SIGNER) { verifierForTests().verify(fixture.build(), UpdateFixture.installed(), 0, now) }
    }

    @Test
    fun reportsNoAndroidUpdate() {
        expect(UpdateCodes.PLATFORM) {
            verifierForTests().verify(ManifestFixture(includeAndroid = false).build(), UpdateFixture.installed(), 0, now)
        }
    }

    @Test
    fun rejectsRevokedManifest() {
        expect(UpdateCodes.REVOKED) {
            verifierForTests().verify(ManifestFixture(revoked = true).build(), UpdateFixture.installed(), 0, now)
        }
    }

    @Test
    fun installedRevokedAllowsTransitionToTrustedFix() {
        // R2.3: a revoked installed release is not a refusal; a non-revoked, newer offer is allowed.
        val fixture = ManifestFixture(revokedReleases = listOf("24"))
        val result = verifierForTests().verify(fixture.build(), UpdateFixture.installed(), 0, now)
        org.junit.Assert.assertTrue(result.installedRevoked)
        org.junit.Assert.assertFalse(result.offeredRevoked)
        assertEquals(25, result.release.versionCode)
    }

    @Test
    fun rejectsOfferedRevokedVersion() {
        val fixture = ManifestFixture(revokedReleases = listOf("25"))
        expect(UpdateCodes.REVOKED_OFFERED) {
            verifierForTests().verify(fixture.build(), UpdateFixture.installed(), 0, now)
        }
    }

    @Test
    fun rejectsWhenBothInstalledAndOfferedAreRevoked() {
        val fixture = ManifestFixture(revokedReleases = listOf("24", "25"))
        val error = assertThrows(UpdateException::class.java) {
            verifierForTests().verify(fixture.build(), UpdateFixture.installed(), 0, now)
        }
        assertEquals(UpdateCodes.REVOKED_OFFERED, error.code)
        org.junit.Assert.assertTrue(error.message.orEmpty().contains("installed and offered"))
    }

    @Test
    fun revokedInstalledBelowMinSupportedMayMoveToFix() {
        // R2.6: the min_supported gate is relaxed only for a revoked installed release.
        val fixture = ManifestFixture(revokedReleases = listOf("24"), minSupportedCode = 30)
        val result = verifierForTests().verify(fixture.build(), UpdateFixture.installed(), 0, now)
        org.junit.Assert.assertTrue(result.installedRevoked)
    }

    @Test
    fun minSupportedStillBlocksWhenInstalledIsTrusted() {
        expect(UpdateCodes.APPLICABILITY) {
            verifierForTests().verify(ManifestFixture(minSupportedCode = 30).build(), UpdateFixture.installed(), 0, now)
        }
    }

    @Test
    fun rejectsRevokedSigningKey() {
        expect(UpdateCodes.KEY_REVOKED) {
            verifierForTests().verify(ManifestFixture(revokedKeys = listOf(UpdateFixture.KEY_ID)).build(), UpdateFixture.installed(), 0, now)
        }
    }

    // ===== R1: signer authority before any revocation write =====

    @Test
    fun revocationOnlySelfRevocationIsAuthorizedButOffersNoInstall() {
        // R1.5: self-revocation without a platform block is a revocation-only manifest.
        val fixture = ManifestFixture(
            includeAndroid = false,
            revokedKeys = listOf(UpdateFixture.KEY_ID),
            revocationSequence = 3,
        )
        val authentic = verifierForTests().verifyAuthentic(fixture.build(), now)
        verifierForTests().verifySignerAuthority(authentic, StoredUpdateState()) // authorized
        val merged = UpdateStateRules.mergeRevocation(StoredUpdateState(), authentic.payload)
        assertEquals(3, merged.revocationSequence)
        org.junit.Assert.assertTrue(merged.revokedKeys.contains(UpdateFixture.KEY_ID))
        // Still no install from a self-revoked key.
        expect(UpdateCodes.KEY_REVOKED) {
            verifierForTests().verifyPolicy(authentic, UpdateFixture.installed(), StoredUpdateState())
        }
    }

    @Test
    fun selfRevocationWithOfferedReleaseIsRejectedBeforeWrite() {
        // R1.5: a self-revoked key may not authorize an install — the gate refuses first.
        val fixture = ManifestFixture(revokedKeys = listOf(UpdateFixture.KEY_ID), revocationSequence = 3)
        val authentic = verifierForTests().verifyAuthentic(fixture.build(), now)
        val stored = StoredUpdateState(revocationSequence = 2)
        expect(UpdateCodes.KEY_REVOKED) { verifierForTests().verifySignerAuthority(authentic, stored) }
        // The coordinator only writes after the gate, so `stored` stays untouched here.
        assertEquals(2, stored.revocationSequence)
        org.junit.Assert.assertTrue(stored.revokedKeys.isEmpty())
    }

    @Test
    fun activeKeyMayPublishRevocations() {
        val fixture = ManifestFixture(
            revokedKeys = listOf(UpdateFixture.ROTATION_KEY_ID),
            revocationSequence = 4,
        )
        val authentic = verifierForTests().verifyAuthentic(fixture.build(), now)
        verifierForTests().verifySignerAuthority(authentic, StoredUpdateState())
        val result = verifierForTests().verifyPolicy(authentic, UpdateFixture.installed(), StoredUpdateState())
        assertEquals(25, result.release.versionCode)
        val merged = UpdateStateRules.mergeRevocation(StoredUpdateState(), authentic.payload)
        org.junit.Assert.assertTrue(merged.revokedKeys.contains(UpdateFixture.ROTATION_KEY_ID))
    }

    @Test
    fun revokedSecondarySignatureKeyBlocksManifest() {
        // R1.3: the gate checks every signer key id, not only payload.key_id.
        val fixture = ManifestFixture()
        val payload = fixture.payloadBytes()
        val envelope = fixture.envelopeOf(
            payload,
            listOf(
                Triple("ES256-DER", UpdateFixture.KEY_ID, UpdateFixture.sign(payload)),
                Triple("ES256-DER", UpdateFixture.ROTATION_KEY_ID, UpdateFixture.sign(payload, UpdateFixture.rotationKeyPair)),
            ),
        )
        val authentic = verifierForTests().verifyAuthentic(envelope, now)
        val stored = StoredUpdateState(revokedKeys = setOf(UpdateFixture.ROTATION_KEY_ID), revocationSequence = 5)
        expect(UpdateCodes.KEY_REVOKED) { verifierForTests().verifySignerAuthority(authentic, stored) }
    }

    @Test
    fun revokedOnlyKillSwitchSavesRevocationsWithoutInstall() {
        // R2.4: revoked:true without a platform block is a kill switch, not an install.
        val fixture = ManifestFixture(revoked = true, includeAndroid = false, revokedReleases = listOf("24"))
        val authentic = verifierForTests().verifyAuthentic(fixture.build(), now)
        verifierForTests().verifySignerAuthority(authentic, StoredUpdateState())
        val merged = UpdateStateRules.mergeRevocation(StoredUpdateState(), authentic.payload)
        org.junit.Assert.assertTrue(merged.revokedReleases.contains("24"))
        expect(UpdateCodes.REVOKED) {
            verifierForTests().verifyPolicy(authentic, UpdateFixture.installed(), StoredUpdateState())
        }
    }

    @Test
    fun revokedTrueWithOfferedReleaseIsRejected() {
        // R2.5: revoked:true plus a release for the platform is contradictory.
        val error = assertThrows(UpdateException::class.java) {
            verifierForTests().verify(ManifestFixture(revoked = true).build(), UpdateFixture.installed(), 0, now)
        }
        assertEquals(UpdateCodes.REVOKED, error.code)
        org.junit.Assert.assertTrue(error.message.orEmpty().contains("contradicts"))
    }

    @Test
    fun acceptsDualSignatureForRotation() {
        val fixture = ManifestFixture()
        val payload = fixture.payloadBytes()
        val envelope = fixture.envelopeOf(
            payload,
            listOf(
                Triple("ES256-DER", UpdateFixture.KEY_ID, UpdateFixture.sign(payload)),
                Triple("ES256-DER", UpdateFixture.ROTATION_KEY_ID, UpdateFixture.sign(payload, UpdateFixture.rotationKeyPair)),
            ),
        )
        val result = verifierForTests().verify(envelope, UpdateFixture.installed(), 0, now)
        assertEquals(25, result.release.versionCode)
    }

    @Test
    fun rejectsPlainHttpArtifactPath() {
        val payload = ManifestFixture(path = "http://45.90.16.221/update/qa/MIGA.apk").payloadBytes()
        val signature = UpdateFixture.sign(payload)
        val envelope = ManifestFixture().envelopeOf(payload, listOf(Triple("ES256-DER", UpdateFixture.KEY_ID, signature)))
        expect(UpdateCodes.SCHEMA) { verifierForTests().verify(envelope, UpdateFixture.installed(), 0, now) }
    }

    @Test
    fun rejectsArtifactPathFromForeignHost() {
        val payload = ManifestFixture(path = "https://evil.example/MIGA.apk").payloadBytes()
        val signature = UpdateFixture.sign(payload)
        val envelope = ManifestFixture().envelopeOf(payload, listOf(Triple("ES256-DER", UpdateFixture.KEY_ID, signature)))
        expect(UpdateCodes.SCHEMA) { verifierForTests().verify(envelope, UpdateFixture.installed(), 0, now) }
    }

    @Test
    fun rejectsNonIntegerNumber() {
        val fixture = ManifestFixture()
        val payload = String(fixture.payloadBytes(), Charsets.UTF_8)
            .replace("\"sequence\":2", "\"sequence\":2.5")
        val signature = UpdateFixture.sign(payload.toByteArray())
        val envelope = fixture.envelopeOf(payload.toByteArray(), listOf(Triple("ES256-DER", UpdateFixture.KEY_ID, signature)))
        expect(UpdateCodes.SCHEMA) { verifierForTests().verify(envelope, UpdateFixture.installed(), 0, now) }
    }

    @Test
    fun rejectsNullField() {
        val fixture = ManifestFixture()
        val payload = String(fixture.payloadBytes(), Charsets.UTF_8).replace("\"revoked\":false", "\"revoked\":null")
        val signature = UpdateFixture.sign(payload.toByteArray())
        val envelope = fixture.envelopeOf(payload.toByteArray(), listOf(Triple("ES256-DER", UpdateFixture.KEY_ID, signature)))
        expect(UpdateCodes.SCHEMA) { verifierForTests().verify(envelope, UpdateFixture.installed(), 0, now) }
    }

    @Test
    fun acceptsManifestWithLongerValidityWindow() {
        val fixture = ManifestFixture(notBefore = now - 86_400, notAfter = now + 30 * 86_400L, generatedAt = now - 3_600)
        val result = verifierForTests().verify(fixture.build(), UpdateFixture.installed(), 0, now)
        assertEquals(2, result.payload.sequence)
    }

    // ===== R1: revocation is authentic data and must be persistable before any early return =====

    @Test
    fun revocationIsAvailableForManifestWithoutAndroidUpdate() {
        val fixture = ManifestFixture(
            includeAndroid = false,
            revokedKeys = listOf(UpdateFixture.ROTATION_KEY_ID),
            revocationSequence = 5,
        )
        val authentic = verifierForTests().verifyAuthentic(fixture.build(), now)
        assertEquals(5, authentic.payload.revocationSequence)
        assertEquals(UpdateFixture.KEY_ID, authentic.payload.keyId)
        assertEquals(setOf(UpdateFixture.ROTATION_KEY_ID), authentic.payload.revokedKeys.toSet())
        // The coordinator records the revocation here; only then does policy refuse "no update".
        expect(UpdateCodes.PLATFORM) {
            verifierForTests().verifyPolicy(authentic, UpdateFixture.installed(), StoredUpdateState())
        }
        val merged = UpdateStateRules.mergeRevocation(StoredUpdateState(), authentic.payload)
        assertEquals(5, merged.revocationSequence)
        assertEquals(setOf(UpdateFixture.ROTATION_KEY_ID), merged.revokedKeys)
        // R1.3: revocation must not move the artifact sequence.
        assertEquals(0, merged.sequence)
    }

    @Test
    fun revokedManifestExposesRevocationBeforeRefusal() {
        val fixture = ManifestFixture(
            revoked = true,
            revokedReleases = listOf("24"),
            revocationSequence = 7,
        )
        val authentic = verifierForTests().verifyAuthentic(fixture.build(), now)
        expect(UpdateCodes.REVOKED) {
            verifierForTests().verifyPolicy(authentic, UpdateFixture.installed(), StoredUpdateState())
        }
        val merged = UpdateStateRules.mergeRevocation(StoredUpdateState(), authentic.payload)
        assertEquals(7, merged.revocationSequence)
        assertEquals(setOf("24"), merged.revokedReleases)
    }

    @Test
    fun storedRevocationBlocksManifestThatForgetsTheKey() {
        val stored = StoredUpdateState(
            revocationSequence = 5,
            revokedKeys = setOf(UpdateFixture.ROTATION_KEY_ID),
        )
        val fixture = ManifestFixture(revocationSequence = 5)
        expect(UpdateCodes.KEY_REVOKED) {
            verifierForTests().verify(fixture.build(), UpdateFixture.installed(), stored, now)
        }
    }

    @Test
    fun storedRevokedKeyRejectsManifestSignedByIt() {
        val stored = StoredUpdateState(
            revocationSequence = 5,
            revokedKeys = setOf(UpdateFixture.KEY_ID),
        )
        val fixture = ManifestFixture(
            revocationSequence = 5,
            revokedKeys = listOf(UpdateFixture.KEY_ID),
        )
        expect(UpdateCodes.KEY_REVOKED) {
            verifierForTests().verify(fixture.build(), UpdateFixture.installed(), stored, now)
        }
    }

    @Test
    fun storedRevokedReleaseOfInstalledVersionNoLongerBlocks() {
        // Was "storedRevokedReleaseBlocksInstall": R2.3 flipped this to an allowed fix.
        val stored = StoredUpdateState(revokedReleases = setOf("24"))
        val result = verifierForTests().verify(ManifestFixture().build(), UpdateFixture.installed(), stored, now)
        org.junit.Assert.assertTrue(result.installedRevoked)
    }

    @Test
    fun rejectsRevocationSequenceRegression() {
        val stored = StoredUpdateState(revocationSequence = 9)
        expect(UpdateCodes.REVOKED) {
            verifierForTests().verify(ManifestFixture(revocationSequence = 8).build(), UpdateFixture.installed(), stored, now)
        }
    }

    // ===== R2: retry with the same manifest is idempotent, anything else is refused =====

    @Test
    fun allowsRetryWithSameSequenceAndSameManifest() {
        val envelope = ManifestFixture(sequence = 5).build()
        val stored = StoredUpdateState(
            sequence = 5,
            manifestSha256 = UpdateManifestParser.sha256Hex(envelope),
        )
        val result = verifierForTests().verify(envelope, UpdateFixture.installed(), stored, now)
        org.junit.Assert.assertTrue(result.retry)
        assertEquals(5, result.payload.sequence)
    }

    @Test
    fun rejectsSameSequenceWithDifferentManifest() {
        val firstEnvelope = ManifestFixture(sequence = 5, generatedAt = now - 120).build()
        val secondEnvelope = ManifestFixture(sequence = 5, generatedAt = now - 60).build()
        val savedSha = UpdateManifestParser.sha256Hex(firstEnvelope)
        val candidateSha = UpdateManifestParser.sha256Hex(secondEnvelope)
        val stored = StoredUpdateState(sequence = 5, manifestSha256 = savedSha)
        val error = assertThrows(UpdateException::class.java) {
            verifierForTests().verify(secondEnvelope, UpdateFixture.installed(), stored, now)
        }
        assertEquals(UpdateCodes.SEQUENCE_CONFLICT, error.code)
        val message = error.message.orEmpty()
        org.junit.Assert.assertTrue(message.contains(savedSha))
        org.junit.Assert.assertTrue(message.contains(candidateSha))
        org.junit.Assert.assertTrue(message.contains("sequence=5"))
    }

    @Test
    fun acceptsHigherSequenceWithoutRetryFlag() {
        val stored = StoredUpdateState(sequence = 5, manifestSha256 = "0".repeat(64))
        val result = verifierForTests().verify(ManifestFixture(sequence = 6).build(), UpdateFixture.installed(), stored, now)
        assertEquals(6, result.payload.sequence)
        org.junit.Assert.assertFalse(result.retry)
    }

    @Test
    fun noUpdateWhenInstalledVersionIsLatest() {
        val authentic = verifierForTests().verifyAuthentic(ManifestFixture(versionCode = 24).build(), now)
        expect(UpdateCodes.DOWNGRADE) {
            verifierForTests().verifyPolicy(authentic, UpdateFixture.installed(), StoredUpdateState())
        }
    }
}
