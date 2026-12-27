package org.miga.android

import org.json.JSONObject
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertSame
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.UUID

class VpsSshDispatchTest {
    private val request = UUID.fromString("ef0a984b-9bb5-4e2d-836c-608eb2506fb4")
    private val route = "0123456789abcdef0123456789abcdef"

    private fun transitCommand(scope: String, operation: String, params: JSONObject) =
        JSONObject().put("scope", scope).put("operation", operation).put("params", params)

    @Test fun transportCapabilitiesUsesAccessArgumentsAndJsonStdin() {
        for (params in listOf(JSONObject(), JSONObject().put("id", route))) {
            val (arguments, stdin) = adminCliDispatch(request, transitCommand("access", "transport_capabilities", params))
            assertEquals(listOf("access", "transport_capabilities", "--json", "--request-id",
                "ef0a984b9bb54e2d836c608eb2506fb4"), arguments)
            assertArrayEquals((params.toString() + "\n").encodeToByteArray(), stdin)
        }
    }

    @Test fun transportV2KeepsRequestIdAndSendsNestedParamsOnlyOverStdin() {
        val params = JSONObject().put("version", 2).put("action", "set_mode")
            .put("id", route).put("mode", "https").put("revision", 9)
        val command = transitCommand("access", "transport_v2", params)
        repeat(2) {
            val (arguments, stdin) = adminCliDispatch(request, command)
            assertEquals(listOf("access", "transport_v2", "--json", "--request-id",
                "ef0a984b9bb54e2d836c608eb2506fb4"), arguments)
            assertArrayEquals((params.toString() + "\n").encodeToByteArray(), stdin)
        }
    }

    @Test fun transportOperationsCannotEscapeTheSshAllowlist() {
        for ((scope, op) in listOf("client" to "transport_capabilities", "server" to "transport_v2",
            "access" to "transport_v3", "access" to "shell", "access" to "transport_v2; whoami")) {
            assertThrows(IllegalArgumentException::class.java) {
                adminCliDispatch(request, transitCommand(scope, op, JSONObject()))
            }
        }
    }

    @Test fun largeLifecycleScriptIsSentOnceOverStdinForBothPrivilegeBranches() {
        val script = "# " + "a".repeat(150_000) + "\nprint('Пример')"
        val (command, bytes) = sshPythonDispatch(script, probeRights = false, stdin = null, scriptOnStdin = true)
        assertEquals("if [ \"\$(id -u)\" = 0 ]; then python3 -; else sudo -n python3 -; fi", command)
        assertArrayEquals(script.encodeToByteArray(), bytes)
    }

    @Test fun ordinaryCommandsKeepTheirOwnInputAndCannotShareItWithAScript() {
        val input = "synthetic".encodeToByteArray()
        val (command, bytes) = sshPythonDispatch("print(1)", true, input, false)
        assertTrue(command.contains("sudo -n -l -- python3 -c 'print(1)'"))
        assertSame(input, bytes)
        assertThrows(IllegalArgumentException::class.java) { sshPythonDispatch("print(1)", false, input, true) }
    }
}
