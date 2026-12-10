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

    def test_baseline_roundtrip(self):
        with tempfile.TemporaryDirectory() as d, \
             mock.patch.object(bve_mcp, 'BASELINE_FILE', os.path.join(d, 'b.json')):
            bve_mcp.remember_baseline('C:\\A.txt', [{'text': 'x', 'file': 'f', 'line': 1}])
            self.assertEqual(bve_mcp.load_baselines()['c:\\a.txt']['errors'], ['x|f'])


if __name__ == '__main__':
    unittest.main()
