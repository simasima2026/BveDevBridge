import os
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(__file__), '..'))
import bve_mcp  # noqa: E402


class LifecycleTest(unittest.TestCase):
    def test_close_when_not_running(self):
        with mock.patch.object(bve_mcp, 'process_inventory', return_value=(bve_mcp.STOPPED, [])):
            r = bve_mcp.close_bve({})
        self.assertTrue(r['closed'])
        self.assertFalse(r['was_running'])

    def test_close_respects_lease(self):
        with mock.patch.object(bve_mcp, 'process_inventory', return_value=(bve_mcp.RUNNING, [])), \
             mock.patch.object(bve_mcp, 'ping_quiet', return_value={'pid': 1, 'lease': {'owner': 'other'}}):
            with self.assertRaises(bve_mcp.ToolError) as cm:
                bve_mcp.close_bve({'owner': 'me'})
        self.assertEqual(cm.exception.code, 'LOCKED')

    def test_install_dll(self):
        with tempfile.TemporaryDirectory() as root:
            pend = os.path.join(root, 'BveDevBridgeCli', 'pending_9.9.9')
            ext = os.path.join(root, '2.0', 'Extensions')
            os.makedirs(pend)
            os.makedirs(ext)
            with open(os.path.join(pend, 'BveDevBridge.dll'), 'wb') as f:
                f.write(b'MZnew')
            with open(os.path.join(ext, 'BveDevBridge.dll'), 'wb') as f:
                f.write(b'MZold')
            with mock.patch.object(bve_mcp, 'BVEEX_DIR', root), \
                 mock.patch.object(bve_mcp, 'bve_running', return_value=bve_mcp.STOPPED), mock.patch.object(bve_mcp, 'DLL_INSTALL_ENABLED', True):
                r = bve_mcp.install_dll({'version': '9.9.9'})
                with open(os.path.join(ext, 'BveDevBridge.dll'), 'rb') as f:
                    self.assertEqual(f.read(), b'MZnew')
                with open(os.path.join(r['backup'], 'BveDevBridge.dll'), 'rb') as f:
                    self.assertEqual(f.read(), b'MZold')
                self.assertEqual(bve_mcp.install_dll({'version': '9.9.9'}).get('note'), 'Already installed')
                with self.assertRaises(bve_mcp.ToolError):
                    bve_mcp.install_dll({'version': '../x'})
            with mock.patch.object(bve_mcp, 'BVEEX_DIR', root), \
                 mock.patch.object(bve_mcp, 'bve_running', return_value=bve_mcp.RUNNING), mock.patch.object(bve_mcp, 'DLL_INSTALL_ENABLED', True):
                with self.assertRaises(bve_mcp.ToolError):
                    bve_mcp.install_dll({'version': '9.9.9'})

    def test_unknown_process_refuses_close_and_install(self):
        with mock.patch.object(bve_mcp, 'process_inventory', return_value=(bve_mcp.UNKNOWN, [])), \
             mock.patch.object(bve_mcp, 'DLL_INSTALL_ENABLED', True), \
             mock.patch.object(bve_mcp.subprocess, 'run') as run:
            for fn, args in [(bve_mcp.close_bve, {'force': True}),
                             (bve_mcp.install_dll, {'version': '9.9.9'})]:
                with self.assertRaises(bve_mcp.ToolError) as cm:
                    fn(args)
                self.assertEqual(cm.exception.code, 'PROCESS_UNKNOWN')
            run.assert_not_called()

    def test_install_disabled(self):
        with mock.patch.object(bve_mcp, 'DLL_INSTALL_ENABLED', False):
            with self.assertRaises(bve_mcp.ToolError) as cm:
                bve_mcp.install_dll({'version': '9.9.9'})
            self.assertEqual(cm.exception.code, 'DISABLED')

    def test_wrong_pid_refused(self):
        row = {'ProcessId': 12, 'Name': 'BveTs.exe',
               'ExecutablePath': bve_mcp.BVE_EXE, 'CreationDate': 'test'}
        with mock.patch.object(bve_mcp, 'process_inventory', return_value=(bve_mcp.RUNNING, [row])), \
             mock.patch.object(bve_mcp, 'ping_quiet', return_value={'pid': 99}), \
             mock.patch.object(bve_mcp.subprocess, 'run') as run:
            with self.assertRaises(bve_mcp.ToolError) as cm:
                bve_mcp.close_bve({'force': True})
            self.assertEqual(cm.exception.code, 'PROCESS_UNKNOWN')
            run.assert_not_called()

    def test_close_asks_again_after_an_incomplete_answer(self):
        row = {'ProcessId': 12, 'Name': 'BveTs.exe', 'ExecutablePath': bve_mcp.BVE_EXE, 'CreationDate': 'test'}
        answers = [(bve_mcp.RUNNING, [row]), (bve_mcp.RUNNING, [row]), (bve_mcp.UNKNOWN, []), (bve_mcp.STOPPED, []), (bve_mcp.STOPPED, []), (bve_mcp.STOPPED, [])]
        with mock.patch.object(bve_mcp, 'process_inventory', side_effect=answers), \
             mock.patch.object(bve_mcp, 'ping_quiet', return_value={'pid': 12}), \
             mock.patch.dict(os.environ, {'SystemRoot': 'x'}), \
             mock.patch.object(bve_mcp.time, 'sleep'), \
             mock.patch.object(bve_mcp.subprocess, 'run', return_value=mock.Mock(returncode=0)) as run:
            self.assertTrue(bve_mcp.close_bve({})['closed'])
            self.assertEqual(run.call_count, 1)

    def test_wait_ready_does_not_take_the_old_scenario_for_the_new_one(self):
        ping = {'pid': 5, 'scenario': True, 'scenario_generation': 3}
        clock = iter(range(1000))
        with mock.patch.object(bve_mcp.bve_cli, 'request', side_effect=lambda *a, **k: dict(ping)), \
             mock.patch.object(bve_mcp, 'call', side_effect=lambda *a, **k: {'ok': True}), \
             mock.patch.object(bve_mcp.time, 'sleep'), \
             mock.patch.object(bve_mcp.time, 'monotonic', side_effect=lambda: next(clock)):
            self.assertFalse(bve_mcp.wait_ready(3, timeout_s=3, pid=5)['ready'])
            self.assertFalse(bve_mcp.wait_ready(timeout_s=3)['ready'])  # still the scenario from before
            ping['scenario_generation'] = 4
            self.assertTrue(bve_mcp.wait_ready(timeout_s=3)['ready'])
            self.assertTrue(bve_mcp.wait_ready(timeout_s=3)['ready'])
            self.assertFalse(bve_mcp.wait_ready(4, timeout_s=3, pid=5)['ready'])
            ping.update(pid=6, scenario_generation=1)  # BVE was restarted by hand
            self.assertTrue(bve_mcp.wait_ready(timeout_s=3)['ready'])

    def test_survey_limit_before_allocation(self):
        for fn in (bve_mcp.survey, lambda args: bve_mcp.positions(args, 50)):
            with self.assertRaises(bve_mcp.ToolError) as cm:
                fn({'from_m': 0, 'to_m': 1e300, 'step_m': 1e-300})
            self.assertEqual(cm.exception.code, 'OUT_OF_RANGE')

    def test_annotations(self):
        for tool in bve_mcp.TOOLS:
            self.assertIn('readOnlyHint', tool['annotations'])
            self.assertIn('destructiveHint', tool['annotations'])
        if not bve_mcp.DLL_INSTALL_ENABLED:
            self.assertNotIn('bve_install_dll', bve_mcp.TOOL_NAMES)

    def test_baseline_roundtrip(self):
        with tempfile.TemporaryDirectory() as d, \
             mock.patch.object(bve_mcp, 'BASELINE_FILE', os.path.join(d, 'b.json')):
            bve_mcp.remember_baseline('C:\\A.txt', [{'text': 'x', 'file': 'f', 'line': 1}])
            self.assertEqual(bve_mcp.load_baselines()['c:\\a.txt']['errors'], ['x|f'])


if __name__ == '__main__':
    unittest.main()
