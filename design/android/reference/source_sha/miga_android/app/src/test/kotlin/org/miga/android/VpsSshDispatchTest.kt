package org.miga.android

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertSame
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class VpsSshDispatchTest {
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
