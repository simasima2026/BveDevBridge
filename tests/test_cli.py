import contextlib
import io
import json
import socket
import threading
import unittest
from unittest.mock import patch
import bve_cli

class CliTests(unittest.TestCase):
    def test_goto_roundtrip(self):
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as server:
            server.bind(('127.0.0.1', 0))
            server.settimeout(2)
            received = []
            def mock():
                data, addr = server.recvfrom(8192)
                req = json.loads(data)
                received.append(req)
                server.sendto(b'{"id":"wrong","protocol":1}', addr)
                server.sendto(json.dumps(dict(id=req['id'],protocol=1,ok=True,distance_m=req['distance_m'],speed_kmh=0)).encode(),addr)
            thread = threading.Thread(target=mock)
            thread.start()
            with patch.object(bve_cli,'PORT',server.getsockname()[1]), contextlib.redirect_stdout(io.StringIO()) as out:
                self.assertEqual(bve_cli.main(['goto','125000.25']),0)
            thread.join()
            self.assertEqual(received[0]['distance_m'],125000.25)
            self.assertTrue(received[0]['stop'])
            self.assertEqual(json.loads(out.getvalue())['distance_m'],125000.25)
    def test_legacy_unverified(self):
        with socket.socket(socket.AF_INET,socket.SOCK_DGRAM) as server:
            server.bind(('127.0.0.1',0)); server.settimeout(1)
            with patch.object(bve_cli,'LEGACY_PORT',server.getsockname()[1]), contextlib.redirect_stdout(io.StringIO()) as out:
                self.assertEqual(bve_cli.main(['--legacy','goto','100.5','--keep-speed']),3)
            self.assertEqual(server.recvfrom(1024)[0],b'setposition 100.50000000')
            self.assertFalse(json.loads(out.getvalue())['verified'])
    def test_timeout(self):
        with socket.socket(socket.AF_INET,socket.SOCK_DGRAM) as server:
            server.bind(('127.0.0.1',0))
            with patch.object(bve_cli,'PORT',server.getsockname()[1]),contextlib.redirect_stdout(io.StringIO()) as out:
                self.assertEqual(bve_cli.main(['--timeout','0.1','status']),2)
            result = json.loads(out.getvalue())
            self.assertFalse(result['ok'])
            self.assertEqual(result['code'], 'TIMEOUT')
    def test_range(self):
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(bve_cli.main(['speed','501']),2)
    def test_legacy_status_unsupported(self):
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(bve_cli.main(['--legacy','status']),2)
    def test_profiler_fields(self):
        cases = [
            (['profile', 'start', '--detail', 'model', '--label', 'a'], 'profile_start', dict(detail='model', max_seconds=60.0, max_frames=3600, label='a')),
            (['profile', 'stop'], 'profile_stop', {}),
            (['profile', 'report', '--section', 'blocks', '--top', '3'], 'profile_report', dict(section='blocks', top=3)),
            (['resources', 'blocks', '--from', '100', '--to', '200'], 'resource_stats',
             dict(kind='blocks', top=15, export=False, hash_budget_ms=0.0, from_m=100.0, to_m=200.0)),
            (['memory-snapshot', 'x', '--resources'], 'memory_snapshot', dict(label='x', resources=True)),
            (['memory-snapshot', 'x', '--objects'], 'memory_snapshot', dict(label='x', resources=False, objects=True)),
            (['memory-diff'], 'memory_snapshots', {}),
            (['memory-diff', '1', '2'], 'memory_diff', {'from': 1, 'to': 2}),
            (['system-counters'], 'system_counters', {}),
            (['auto-run', 'start', '--until-station', '12', '--fast-forward', '--not-on-time'], 'auto_run_start',
             dict(until_station=12, fast_forward=True, on_time=False)),
            (['auto-run', 'start', '--until-station', '高崎', '--label', 'a'], 'auto_run_start', dict(until_station='高崎', label='a')),
            (['auto-run', 'status', '--label', 'ignored'], 'auto_run_status', {}),
            (['auto-run', 'start', '--air-brake-below', '0', '--air-brake-fill', '4.5'], 'auto_run_start', dict(air_brake_below_kmh=0.0, air_brake_fill_s=4.5)),
            (['auto-run', 'start', '--air-brake', 'auto'], 'auto_run_start', dict(air_brake='auto')),
            (['auto-run', 'report', '--section', 'samples', '--from-m', '10', '--to-m', '20.5'], 'auto_run_report', {'section': 'samples', 'from_m': 10.0, 'to_m': 20.5}),
            (['auto-run', 'report', '--section', 'events', '--from', '40'], 'auto_run_report', {'section': 'events', 'from': 40}),
            (['model-trial', 'load', '--structure', 'wall'], 'model_trial', dict(action='load', structure='wall')),
            (['model-trial', 'load-changed'], 'model_trial', dict(action='load_changed')),
            (['model-trial', 'show', '--original'], 'model_trial', dict(action='show', visible=False)),
        ]
        for argv, command, fields in cases:
            with patch.object(bve_cli, 'request', return_value=dict(ok=True)) as sent, contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(bve_cli.main(argv), 0)
            sent.assert_called_once_with(command, timeout=3.0, **fields)
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(bve_cli.main(['memory-diff', '1']), 2)
    def test_pause_fields(self):
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as server:
            server.bind(('127.0.0.1', 0)); server.settimeout(2)
            got = []
            def mock():
                data, addr = server.recvfrom(8192); req = json.loads(data); got.append(req)
                server.sendto(json.dumps(dict(id=req['id'], protocol=1, ok=True, paused=True)).encode(), addr)
            t = threading.Thread(target=mock); t.start()
            with patch.object(bve_cli,'PORT',server.getsockname()[1]), contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(bve_cli.main(['pause','on']),0)
            t.join()
            self.assertEqual(got[0]['command'], 'pause'); self.assertIs(got[0]['paused'], True)
    def test_fcam_and_map_only_reload_fields(self):
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as server:
            server.bind(('127.0.0.1', 0)); server.settimeout(2)
            got = []
            def mock():
                for _ in range(2):
                    data, addr = server.recvfrom(8192); req = json.loads(data); got.append(req)
                    server.sendto(json.dumps(dict(id=req['id'], protocol=1, ok=True)).encode(), addr)
            t = threading.Thread(target=mock); t.start()
            with patch.object(bve_cli,'PORT',server.getsockname()[1]), contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(bve_cli.main(['fcam','151500','--y','20','--pitch','30','--zoom','2','--track','s0']),0)
                self.assertEqual(bve_cli.main(['reload','--map-only']),0)
            t.join()
            self.assertEqual((got[0]['distance_m'], got[0]['y_m'], got[0]['pitch_deg'], got[0]['zoom'], got[0]['track']), (151500, 20, 30, 2, 's0'))
            self.assertIs(got[0]['hide_panel'], True)
            self.assertIs(got[1]['structures'], False)
if __name__ == '__main__': unittest.main()
