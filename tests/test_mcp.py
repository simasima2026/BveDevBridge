import base64
import json
import os
import socket
import subprocess
import sys
import tempfile
import threading
import unittest

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PNG_1PX = base64.b64decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==')


class MockBridge:
    """Simulates BveDevBridge over UDP: frames advance on every request."""

    def __init__(self):
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind(('127.0.0.1', 0))
        self.sock.settimeout(0.2)
        self.port = self.sock.getsockname()[1]
        self.requests = []
        self.frame = 100
        self.generation = 1
        self.location = 1000.0
        self.shot = None
        self.reload_polls = 0
        self.dialog_open = False
        self.fail_goto = False
        self.old_dll = False
        self.profiling = False
        self.counter_polls = 0
        self.stop = False
        self.tmp = tempfile.mkdtemp()
        self.thread = threading.Thread(target=self.run, daemon=True)
        self.thread.start()

    def run(self):
        while not self.stop:
            try:
                data, addr = self.sock.recvfrom(65535)
            except socket.timeout:
                continue
            req = json.loads(data)
            self.requests.append(req)
            self.frame += 1
            reply = self.reply(req)
            if reply is not None:
                reply.update(id=req['id'], protocol=1, frame=self.frame, scenario_generation=self.generation)
                self.sock.sendto(json.dumps(reply).encode(), addr)

    def reply(self, req):
        cmd = req['command']
        if cmd == 'ping' and self.dialog_open:
            return dict(ok=True, scenario=False, load_dialog=dict(open=True, errors=3, new_errors=1))
        if cmd == 'ping':
            if self.reload_polls:
                self.reload_polls -= 1
                if self.reload_polls == 0:
                    self.generation += 1
                    return dict(ok=True, scenario=True, last_restore=dict(ok=True, distance_m=self.location))
                return None  # "busy loading": no reply
            return dict(ok=True, scenario=True)
        if cmd == 'goto' and self.fail_goto:
            return dict(ok=False, code='LOCKED', error='in use')
        if cmd == 'goto':
            if 'station' in req:
                if req['station'] == 'nowhere':
                    return dict(ok=False, code='NOT_FOUND', error='No station matches')
                self.location = 227000.0 + req.get('offset_m', 0)
            elif 'delta_m' in req:
                self.location += req['delta_m']
            else:
                self.location = req['distance_m']
            return dict(ok=True, requested_m=self.location, distance_m=self.location, frame_at_move=self.frame)
        if cmd == 'screenshot':
            path = os.path.join(self.tmp, 'shot.png')
            with open(path, 'wb') as f:
                f.write(PNG_1PX)
            self.shot = dict(seq=7, path=path, ok=True, width=1, height=1)
            return dict(ok=True, queued=True, seq=7, path=path, distance_m=self.location)
        if cmd == 'last_screenshot':
            return dict(ok=True, screenshot=self.shot)
        if cmd == 'diff':
            path = os.path.join(self.tmp, 'diff.jpg')
            with open(path, 'wb') as f:
                f.write(PNG_1PX)
            return dict(ok=True, diff=dict(path=path, changed_percent=1.5))
        if cmd == 'perf':
            return dict(ok=True, perf=dict(fps=60.0 - self.location / 1000.0, frames=60, frame_ms_mean=20.0))
        if cmd.startswith(('profile_', 'resource_', 'memory_', 'system_')):
            return self.profiler(cmd, req)
        if cmd in ('time', 'light', 'draw_range', 'signals'):
            return dict(ok=True, echo=req)
        if cmd.startswith('auto_run_') or cmd == 'model_trial':
            return dict(ok=False, code='UNSUPPORTED_COMMAND', version='0.7.0') if self.old_dll else dict(ok=True, echo=req)
        if cmd == 'camera':
            return dict(ok=True, frame_at_move=self.frame)
        if cmd == 'open_scenario':
            self.reload_polls = 3
            return dict(ok=True, opening=req['path'], previous_generation=self.generation)
        if cmd == 'claim':
            return dict(ok=True, lease=dict(owner=req['owner']))
        if cmd == 'load_errors':
            return dict(ok=True, dialog_open=self.dialog_open, count=3, new_count=1, new_errors=[dict(text='x', file='a.txt', line=3)])
        if cmd == 'memory':
            return dict(ok=True, memory=dict(virtual_mb=2900, headroom_mb=1196, risk='low'), loads=[])
        if cmd == 'sheet':
            path = os.path.join(self.tmp, 'sheet.jpg')
            with open(path, 'wb') as f:
                f.write(PNG_1PX)
            return dict(ok=True, sheet=dict(path=path, count=len(req['paths'])))
        if cmd == 'fcam':
            return dict(ok=True, fcam={}, train_moved=False, frame_at_move=self.frame, camera={'mode': 'free'})
        if cmd == 'reload':
            self.reload_polls = 3
            return dict(ok=True, reloading=True, previous_generation=self.generation)
        return dict(ok=True, distance_m=self.location, speed_kmh=0, paused=False,
                    camera=dict(mode='free', distance_m=151500, x_m=5, y_m=12, yaw_deg=30, pitch_deg=10, zoom=2,
                                track=None, hide_panel=True, hide_overlays=True))

    def profiler(self, cmd, req):
        if self.old_dll:
            return dict(ok=False, code='UNSUPPORTED_COMMAND', error='Unsupported command: ' + cmd, version='0.6.2')
        measured = dict(fps=10.0, frames=20, frame_ms=dict(mean=100.0, median=90.0, p95=150.0, p99=200.0, max=210.0),
                        cpu_side_ms=dict(main_draw=dict(mean=95.0), structures=dict(mean=80.0)),
                        per_frame=dict(direct3d_draw_calls=dict(mean=self.location, max=9999), triangles=dict(mean=5e5, max=6e5)),
                        gc=dict(gen2=1))
        if cmd == 'profile_start':
            self.profiling = True
            return dict(ok=True, profile=dict(setup_ms=12.5))
        if cmd == 'profile_cut':
            return dict(ok=True, profile=measured)
        if cmd == 'profile_stop':
            self.profiling = False
            return dict(ok=True, running=False, profile=measured, files={'summary.json': 'x'})
        if cmd == 'profile_report':
            return dict(ok=True, **{req['section']: [dict(name='a', top=req['top'])]})
        if cmd == 'system_counters':
            self.counter_polls += 1
            running = self.counter_polls % 3 != 0
            return dict(ok=True, running=running, counters=None if running else dict(gpu_engine_percent={'3D': 40.0}))
        return dict(ok=True, echo=req)

    def close(self):
        self.stop = True
        self.thread.join()
        self.sock.close()


VIEWS = os.path.join(tempfile.mkdtemp(), 'views.json')


def session(port, calls):
    msgs = [{'jsonrpc': '2.0', 'id': 1, 'method': 'initialize',
             'params': {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': 't', 'version': '0'}}},
            {'jsonrpc': '2.0', 'method': 'notifications/initialized'}]
    for i, (name, args) in enumerate(calls, start=10):
        msgs.append({'jsonrpc': '2.0', 'id': i, 'method': 'tools/call', 'params': {'name': name, 'arguments': args}})
    code = ("import sys; sys.path.insert(0, %r); import bve_cli; bve_cli.PORT=%d; import bve_mcp; bve_mcp.main()") % (HERE, port)
    p = subprocess.run([sys.executable, '-c', code], input=''.join(json.dumps(m) + '\n' for m in msgs).encode(),
                       capture_output=True, timeout=60, env=dict(os.environ, PYTHONIOENCODING='utf-8', BVE_DEV_BRIDGE_VIEWS=VIEWS))
    out = {m['id']: m for m in (json.loads(l) for l in p.stdout.decode().splitlines() if l.strip())}
    return out


class McpTests(unittest.TestCase):
    def setUp(self):
        self.bridge = MockBridge()

    def tearDown(self):
        self.bridge.close()

    def test_tools_list_and_errors(self):
        code = ("import sys; sys.path.insert(0, %r); import bve_mcp; bve_mcp.main()") % HERE
        msgs = [{'jsonrpc': '2.0', 'id': 2, 'method': 'tools/list'},
                {'jsonrpc': '2.0', 'id': 3, 'method': 'tools/call', 'params': {'name': 'nope', 'arguments': {}}},
                {'jsonrpc': '2.0', 'id': 4, 'method': 'foo'}]
        p = subprocess.run([sys.executable, '-c', code], input=''.join(json.dumps(m) + '\n' for m in msgs).encode(),
                           capture_output=True, timeout=30)
        out = {m['id']: m for m in (json.loads(l) for l in p.stdout.decode().splitlines())}
        names = [t['name'] for t in out[2]['result']['tools']]
        for n in ['bve_ping', 'bve_status', 'bve_goto', 'bve_speed', 'bve_pause', 'bve_screenshot', 'bve_camera',
                  'bve_reload', 'bve_wait_ready', 'bve_stations', 'bve_track', 'bve_structures', 'bve_fcam',
                  'bve_claim', 'bve_release', 'bve_load_errors', 'bve_load_dialog', 'bve_load_policy', 'bve_memory', 'bve_survey', 'bve_scenarios', 'bve_open_scenario',
                  'bve_diff', 'bve_view_save', 'bve_view_load', 'bve_view_list', 'bve_view_delete', 'bve_time', 'bve_light',
                  'bve_draw_range', 'bve_signals', 'bve_perf', 'bve_perf_survey',
                  'bve_render_profile', 'bve_profile_start', 'bve_profile_stop', 'bve_profile_report',
                  'bve_resource_stats', 'bve_memory_snapshot', 'bve_memory_diff', 'bve_auto_run', 'bve_model_trial']:
            self.assertIn(n, names)
        self.assertEqual(out[3]['error']['code'], -32602)
        self.assertEqual(out[4]['error']['code'], -32601)

    def test_goto_modes_and_render_wait(self):
        out = session(self.bridge.port, [
            ('bve_goto', {'distance_m': 151500}),
            ('bve_goto', {'delta_m': -100}),
            ('bve_goto', {'station': '長野', 'offset_m': -50}),
            ('bve_goto', {'station': 'nowhere'}),
            ('bve_goto', {'distance_m': 1, 'delta_m': 2}),
            ('bve_speed', {'speed_kmh': 'fast'}),
        ])
        r = out[10]['result']
        self.assertFalse(r['isError'])
        self.assertTrue(r['structuredContent']['rendered'])
        self.assertTrue(self.bridge.requests[0]['stop'])
        self.assertEqual(out[11]['result']['structuredContent']['distance_m'], 151400)
        self.assertEqual(out[12]['result']['structuredContent']['distance_m'], 226950)
        self.assertEqual(out[13]['result']['structuredContent']['code'], 'NOT_FOUND')
        self.assertEqual(out[14]['result']['structuredContent']['code'], 'BAD_ARGUMENT')
        self.assertEqual(out[15]['result']['structuredContent']['code'], 'BAD_ARGUMENT')

    def test_screenshot_returns_image(self):
        out = session(self.bridge.port, [('bve_screenshot', {'format': 'png', 'max_width': 640})])
        r = out[10]['result']
        self.assertFalse(r['isError'])
        self.assertEqual(r['content'][0]['type'], 'image')
        self.assertEqual(base64.b64decode(r['content'][0]['data']), PNG_1PX)
        req = [q for q in self.bridge.requests if q['command'] == 'screenshot'][0]
        self.assertEqual((req['format'], req['max_width']), ('png', 640))

    def test_reload_waits_for_new_generation(self):
        out = session(self.bridge.port, [('bve_reload', {'wait_s': 20})])
        r = out[10]['result']['structuredContent']
        self.assertTrue(r['ready'])
        self.assertTrue([q for q in self.bridge.requests if q['command'] == 'reload'][0]['keep_position'])

    def test_fcam_fields_and_reload_map_only(self):
        out = session(self.bridge.port, [
            ('bve_fcam', {'station': '長野', 'offset_m': -30, 'x_m': 5, 'y_m': 12, 'yaw_deg': 180, 'zoom': 2,
                          'track': 'ns0', 'hide_overlays': False}),
            ('bve_fcam', {'reset': True}),
            ('bve_fcam', {'track': 5}),
            ('bve_reload', {'structures': False, 'wait_s': 20}),
            ('bve_camera', {'z_m': 10, 'zoom': 3}),
        ])
        r = out[10]['result']
        self.assertFalse(r['isError'])
        self.assertTrue(r['structuredContent']['rendered'])
        fc = [q for q in self.bridge.requests if q['command'] == 'fcam']
        self.assertEqual(fc[0]['station'], '長野')
        self.assertEqual((fc[0]['offset_m'], fc[0]['x_m'], fc[0]['y_m'], fc[0]['yaw_deg'], fc[0]['zoom']), (-30, 5, 12, 180, 2))
        self.assertEqual(fc[0]['track'], 'ns0')
        self.assertIs(fc[0]['hide_overlays'], False)
        self.assertNotIn('hide_panel', fc[0])
        self.assertIs(fc[1]['reset'], True)
        self.assertEqual(out[12]['result']['structuredContent']['code'], 'BAD_ARGUMENT')
        rl = [q for q in self.bridge.requests if q['command'] == 'reload'][0]
        self.assertIs(rl['structures'], False)
        self.assertTrue(out[13]['result']['structuredContent']['ready'])
        cam = [q for q in self.bridge.requests if q['command'] == 'camera'][0]
        self.assertEqual((cam['z_m'], cam['zoom']), (10, 3))

    def test_owner_is_forwarded_and_tools_have_owner(self):
        out = session(self.bridge.port, [('bve_claim', {'owner': 'QA北長野', 'ttl_s': 600}),
                                         ('bve_goto', {'distance_m': 5, 'owner': 'QA北長野'}),
                                         ('bve_memory', {})])
        self.assertFalse(out[10]['result']['isError'])
        claim = [q for q in self.bridge.requests if q['command'] == 'claim'][0]
        self.assertEqual((claim['owner'], claim['ttl_s']), ('QA北長野', 600))
        goto = [q for q in self.bridge.requests if q['command'] == 'goto'][0]
        self.assertEqual(goto['owner'], 'QA北長野')
        status_after = [q for q in self.bridge.requests if q['command'] == 'status']
        self.assertTrue(all(q.get('owner') == 'QA北長野' for q in status_after))
        mem = [q for q in self.bridge.requests if q['command'] == 'memory'][0]
        self.assertNotIn('owner', mem)
        self.assertEqual(out[12]['result']['structuredContent']['memory']['risk'], 'low')

    def test_survey_returns_one_sheet(self):
        out = session(self.bridge.port, [('bve_survey', {'from_m': 1000, 'to_m': 1100, 'step_m': 50, 'y_m': 20,
                                                         'pitch_deg': 30, 'labels': True, 'label_filter': 'CLP1'})])
        r = out[10]['result']
        self.assertFalse(r['isError'], r)
        self.assertEqual([c['type'] for c in r['content']], ['image', 'text'])
        self.assertEqual([x['distance_m'] for x in r['structuredContent']['shots']], [1000, 1050, 1100])
        fc = [q for q in self.bridge.requests if q['command'] == 'fcam']
        self.assertEqual((fc[0]['y_m'], fc[0]['pitch_deg']), (20, 30))
        self.assertNotIn('y_m', fc[1])
        shots = [q for q in self.bridge.requests if q['command'] == 'screenshot']
        self.assertTrue(all(q['labels'] and q['label_filter'] == 'CLP1' for q in shots))
        sheet = [q for q in self.bridge.requests if q['command'] == 'sheet'][0]
        self.assertEqual(sheet['captions'], ['1,000 m', '1,050 m', '1,100 m'])
        too_many = session(self.bridge.port, [('bve_survey', {'from_m': 0, 'to_m': 10000, 'step_m': 10})])
        self.assertEqual(too_many[10]['result']['structuredContent']['code'], 'OUT_OF_RANGE')

    def test_reload_stops_at_new_load_errors(self):
        self.bridge.dialog_open = True
        out = session(self.bridge.port, [('bve_reload', {'wait_s': 10})])
        r = out[10]['result']['structuredContent']
        self.assertEqual(r['code'], 'LOAD_ERRORS_PENDING')
        self.assertEqual(r['load_errors']['new_count'], 1)
        rl = [q for q in self.bridge.requests if q['command'] == 'reload'][0]
        self.assertEqual(rl['auto_continue'], 'known')

    def test_scenarios_and_open(self):
        d = tempfile.mkdtemp()
        sub = os.path.join(d, '000_QA'); os.mkdir(sub)
        with open(os.path.join(sub, 'a.txt'), 'w', encoding='shift_jis', newline='\r\n') as f:
            f.write('BveTs Scenario 2.00:shift_jis\nTitle = あさま517号 QA\nRouteTitle = 長野新幹線\nRoute = ..\\r.txt\n')
        with open(os.path.join(d, 'notes.txt'), 'w') as f:
            f.write('hello')
        out = session(self.bridge.port, [('bve_scenarios', {'directory': d}),
                                         ('bve_scenarios', {'directory': d, 'filter': 'zzz'}),
                                         ('bve_open_scenario', {'path': os.path.join(sub, 'a.txt'), 'wait_s': 20}),
                                         ('bve_open_scenario', {'path': os.path.join(d, 'notes.txt')})])
        r = out[10]['result']['structuredContent']
        self.assertEqual(r['count'], 1)
        self.assertEqual(r['scenarios'][0]['title'], 'あさま517号 QA')
        self.assertEqual(r['scenarios'][0]['route_title'], '長野新幹線')
        self.assertEqual(out[11]['result']['structuredContent']['count'], 0)
        opened = out[12]['result']['structuredContent']
        self.assertTrue(opened['ready'], opened)
        req = [q for q in self.bridge.requests if q['command'] == 'open_scenario'][0]
        self.assertEqual(req['auto_continue'], 'known')
        self.assertEqual(out[13]['result']['structuredContent']['code'], 'BAD_ARGUMENT')

    def test_views_roundtrip(self):
        out = session(self.bridge.port, [('bve_view_save', {'name': '北長野 上屋俯瞰', 'note': 'before'}),
                                         ('bve_view_list', {}),
                                         ('bve_view_load', {'name': '北長野 上屋俯瞰'}),
                                         ('bve_view_load', {'name': 'nope'}),
                                         ('bve_view_delete', {'name': '北長野 上屋俯瞰'})])
        self.assertFalse(out[10]['result']['isError'], out[10])
        self.assertEqual(out[11]['result']['structuredContent']['count'], 1)
        self.assertTrue(out[12]['result']['structuredContent']['rendered'])
        fc = [q for q in self.bridge.requests if q['command'] == 'fcam'][-1]
        self.assertEqual((fc['distance_m'], fc['x_m'], fc['y_m'], fc['yaw_deg'], fc['zoom']), (151500, 5, 12, 30, 2))
        self.assertEqual(out[13]['result']['structuredContent']['code'], 'NOT_FOUND')
        self.assertFalse(out[14]['result']['isError'])

    def test_perf_survey_lists_slowest(self):
        out = session(self.bridge.port, [('bve_perf_survey', {'from_m': 1000, 'to_m': 3000, 'step_m': 1000, 'settle_s': 0.3, 'window_s': 0.3})])
        r = out[10]['result']['structuredContent']
        self.assertEqual([x['distance_m'] for x in r['rows']], [1000, 2000, 3000])
        self.assertEqual(r['slowest'][0]['distance_m'], 3000)

    def test_perf_survey_with_detail_uses_one_profile(self):
        out = session(self.bridge.port, [('bve_perf_survey', {'distances': [1000, 2000], 'settle_s': 0.3, 'window_s': 0.3,
                                                              'detail': 'block', 'owner': 'me'})])
        r = out[10]['result']['structuredContent']
        self.assertEqual([(x['distance_m'], x['direct3d_draw_calls'], x['frame_ms_p99']) for x in r['rows']],
                         [(1000, 1000, 200.0), (2000, 2000, 200.0)])
        self.assertEqual((r['rows'][0]['private_mb'], r['rows'][0]['main_draw_ms']), (None, 95.0))
        self.assertEqual(r['not_measured'], [])
        commands = [q['command'] for q in self.bridge.requests]
        self.assertEqual((commands.count('profile_start'), commands.count('profile_cut'), commands.count('profile_stop')), (1, 4, 1))
        self.assertTrue(all(q.get('owner') == 'me' for q in self.bridge.requests))

    def test_perf_survey_stops_the_profile_after_an_error(self):
        self.bridge.fail_goto = True
        out = session(self.bridge.port, [('bve_perf_survey', {'distances': [1000], 'settle_s': 0.3, 'window_s': 0.3, 'detail': 'frame'})])
        self.assertFalse(out[10]['result']['structuredContent']['rows'][0]['ok'])
        self.assertFalse(self.bridge.profiling)

    def test_render_profile_reports_overhead_and_rankings(self):
        out = session(self.bridge.port, [('bve_render_profile', {'seconds': 1, 'compare_overhead': True, 'top': 3, 'label': '熊谷'}),
                                         ('bve_render_profile', {'detail': 'frame', 'seconds': 1}),
                                         ('bve_render_profile', {'detail': 'everything'}),
                                         ('bve_render_profile', {'seconds': 60})])
        r = out[10]['result']['structuredContent']
        self.assertEqual((r['models'], r['blocks']), ([dict(name='a', top=3)],) * 2)
        self.assertEqual(r['system_counters'], {'gpu_engine_percent': {'3D': 40.0}})
        self.assertEqual((r['overhead']['frame_ms_on'], r['overhead']['added_ms'], r['overhead']['added_percent']), (100.0, 80.0, 400.0))
        start = [q for q in self.bridge.requests if q['command'] == 'profile_start'][0]
        self.assertEqual((start['detail'], start['label']), ('model', '熊谷'))
        plain = out[11]['result']['structuredContent']
        self.assertNotIn('models', plain)
        self.assertNotIn('overhead', plain)
        self.assertEqual(out[12]['result']['structuredContent']['code'], 'BAD_ARGUMENT')
        self.assertEqual(out[13]['result']['structuredContent']['code'], 'OUT_OF_RANGE')
        self.assertFalse(self.bridge.profiling)

    def test_profiler_commands_and_old_dll(self):
        calls = [('bve_profile_start', {'detail': 'block', 'max_seconds': 5, 'label': 'x'}),
                 ('bve_profile_stop', {}),
                 ('bve_profile_report', {'section': 'models', 'sort': 'triangles_per_frame', 'top': 5}),
                 ('bve_resource_stats', {'kind': 'textures', 'find_duplicates_ms': 500, 'export': True}),
                 ('bve_memory_snapshot', {'label': 'a', 'resources': True, 'counters': False, 'objects': False}),
                 ('bve_memory_diff', {}),
                 ('bve_memory_diff', {'from': 1, 'to': 2}),
                 ('bve_memory_diff', {'from': 1}),
                 ('bve_resource_stats', {'kind': 'sounds'})]
        out = session(self.bridge.port, calls)
        sent = [q for q in self.bridge.requests]
        self.assertEqual([q['command'] for q in sent], ['profile_start', 'profile_stop', 'profile_report', 'resource_stats',
                                                        'memory_snapshot', 'memory_snapshots', 'memory_diff'])
        self.assertEqual((sent[2]['section'], sent[2]['sort'], sent[2]['top']), ('models', 'triangles_per_frame', 5))
        self.assertEqual((sent[3]['kind'], sent[3]['hash_budget_ms'], sent[3]['export']), ('textures', 500, True))
        self.assertEqual((sent[4]['label'], sent[4]['resources'], sent[4]['objects']), ('a', True, False))
        self.assertEqual((sent[6]['from'], sent[6]['to']), (1, 2))
        self.assertEqual([out[i]['result']['structuredContent']['code'] for i in (17, 18)], ['BAD_ARGUMENT'] * 2)
        self.bridge.old_dll = True
        out = session(self.bridge.port, [('bve_memory_diff', {}), ('bve_render_profile', {'seconds': 1})])
        for i in (10, 11):
            r = out[i]['result']
            self.assertTrue(r['isError'])
            self.assertIn('0.7.0', r['structuredContent']['hint'])

    def test_auto_run_and_model_trial(self):
        out = session(self.bridge.port, [
            ('bve_auto_run', {'action': 'start', 'until_station': '高崎', 'max_speed_kmh': 240, 'fast_forward': True, 'section': 'events', 'owner': 'me'}),
            ('bve_auto_run', {}),
            ('bve_auto_run', {'action': 'report', 'section': 'events', 'from': 10, 'mode': 'plan'}),
            ('bve_auto_run', {'action': 'start', 'fast_forward': 'yes'}),
            ('bve_auto_run', {'action': 'drive'}),
            ('bve_model_trial', {'action': 'load', 'structure': 'wall', 'file': r'C:\\a\\b.x'}),
            ('bve_model_trial', {'action': 'show'}),
            ('bve_model_trial', {'action': 'show', 'visible': False}),
        ])
        sent = [{k: v for k, v in q.items() if k not in ('id', 'protocol', 'expires_ms', 'generation')} for q in self.bridge.requests]
        self.assertEqual([q['command'] for q in sent], ['auto_run_start', 'auto_run_status', 'auto_run_report', 'model_trial', 'model_trial'])
        self.assertEqual((sent[0]['until_station'], sent[0]['max_speed_kmh'], sent[0]['fast_forward'], sent[0]['owner']), ('高崎', 240, True, 'me'))
        self.assertNotIn('section', sent[0])
        self.assertEqual(sent[2]['from'], 10)
        self.assertNotIn('mode', sent[2])
        self.assertEqual((sent[3]['action'], sent[3]['structure']), ('load', 'wall'))
        self.assertIs(sent[4]['visible'], False)
        for i in (13, 14, 16):
            self.assertEqual(out[i]['result']['structuredContent']['code'], 'BAD_ARGUMENT')
        self.bridge.old_dll = True
        out = session(self.bridge.port, [('bve_auto_run', {'action': 'start'}), ('bve_model_trial', {})])
        for i in (10, 11):
            self.assertIn('0.8.0', out[i]['result']['structuredContent']['hint'])

    def test_reload_compare_returns_diff(self):
        out = session(self.bridge.port, [('bve_reload', {'compare': True, 'structures': False, 'wait_s': 20})])
        r = out[10]['result']
        self.assertFalse(r['isError'], r)
        self.assertEqual(r['content'][0]['type'], 'image')
        self.assertEqual(r['structuredContent']['compare']['changed_percent'], 1.5)
        shots = [q for q in self.bridge.requests if q['command'] == 'screenshot']
        self.assertEqual(len(shots), 2)

    def test_light_time_signals_validation(self):
        out = session(self.bridge.port, [('bve_light', {'preset': 'night'}),
                                         ('bve_light', {'ambient': [300, 0, 0]}),
                                         ('bve_time', {'time': '19:30'}),
                                         ('bve_time', {'time': '19:30', 'delta_s': 5}),
                                         ('bve_signals', {'ahead': 3, 'panel_indexes': [10, 11]}),
                                         ('bve_draw_range', {'back_m': 600})])
        self.assertEqual(out[10]['result']['structuredContent']['echo']['preset'], 'night')
        self.assertEqual(out[11]['result']['structuredContent']['code'], 'BAD_ARGUMENT')
        self.assertEqual(out[12]['result']['structuredContent']['echo']['time'], '19:30')
        self.assertEqual(out[13]['result']['structuredContent']['code'], 'BAD_ARGUMENT')
        self.assertEqual(out[14]['result']['structuredContent']['echo']['panel_indexes'], [10, 11])
        self.assertEqual(out[15]['result']['structuredContent']['echo']['back_m'], 600)

    def test_timeout_is_coded_tool_error(self):
        self.bridge.close()
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.bind(('127.0.0.1', 0))
        try:
            out = session(s.getsockname()[1], [('bve_ping', {})])
        finally:
            s.close()
        r = out[10]['result']
        self.assertTrue(r['isError'])
        self.assertEqual(r['structuredContent']['code'], 'TIMEOUT')
        self.bridge = MockBridge()


if __name__ == '__main__':
    unittest.main()
