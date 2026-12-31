#!/usr/bin/env python3
"""BVE production CLI. Standard library only. All traffic stays on loopback."""
import argparse
import json
import math
import os
import socket
import sys
import time
import uuid

HOST = '127.0.0.1'
PORT = 10493
LEGACY_PORT = 10492


def finite(value):
    try:
        x = float(value)
    except ValueError as exc:
        raise argparse.ArgumentTypeError('expected a number') from exc
    if not math.isfinite(x):
        raise argparse.ArgumentTypeError('expected a finite number')
    return x


def request(command, timeout=3.0, **fields):
    token = uuid.uuid4().hex
    packet = dict(protocol=1, id=token, command=command,
                  deadline_ms=int((time.time() + timeout) * 1000), **fields)
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
        sock.connect((HOST, PORT))
        sock.send(json.dumps(packet, allow_nan=False).encode('utf-8'))
        end = time.monotonic() + timeout
        while True:
            remaining = end - time.monotonic()
            if remaining <= 0:
                raise TimeoutError('No matching reply; execution state unknown. Check status before retrying.')
            sock.settimeout(remaining)
            try:
                reply = json.loads(sock.recv(65535))
            except (ValueError, UnicodeError):
                continue
            # socket.timeout is not an alias of TimeoutError before Python 3.10.
            except (socket.timeout, TimeoutError, ConnectionRefusedError, ConnectionResetError) as exc:
                raise TimeoutError('No reply from BveDevBridge; execution state unknown. Check BVE and retry status.') from exc
            if isinstance(reply, dict) and reply.get('id') == token and reply.get('protocol') == 1:
                return reply


def legacy_send(command, **fields):
    if command == 'goto':
        value = fields['distance_m']
        messages = [f'setposition {value:.8f}']
        if fields.get('stop'):
            messages.append('setspeed 0')
    elif command == 'speed':
        value = fields['speed_kmh']
        if not value.is_integer():
            raise ValueError('BveSpeedInterface requires an integer speed in km/h')
        messages = [f'setspeed {int(value)}']
    else:
        raise ValueError('BveSpeedInterface has no acknowledgement or state query')
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
        for message in messages:
            sock.sendto(message.encode('ascii'), (HOST, LEGACY_PORT))
            if len(messages) > 1:
                time.sleep(0.08)
    return dict(ok=None, backend='legacy', sent=True, verified=False, messages=messages,
                warning='UDP send only; BVE execution is not confirmed.')


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--legacy', action='store_true', help='use BveSpeedInterface instead of BveEX bridge')
    parser.add_argument('--timeout', type=finite, default=3.0)
    parser.add_argument('--owner', help='lease holder name (bridge 0.5.0+)')
    sub = parser.add_subparsers(dest='command', required=True)
    sub.add_parser('ping')
    sub.add_parser('status')
    goto = sub.add_parser('goto', help='move train: absolute distance [m], --delta, or --station')
    goto.add_argument('distance_m', type=finite, nargs='?')
    goto.add_argument('--delta', type=finite, help='relative move [m] (bridge 0.3.0+)')
    goto.add_argument('--station', help='station name or index (bridge 0.3.0+)')
    goto.add_argument('--offset', type=finite, help='with --station: offset from the stop position [m]')
    goto.add_argument('--keep-speed', action='store_true')
    speed = sub.add_parser('speed')
    speed.add_argument('speed_kmh', type=finite)
    pause = sub.add_parser('pause', help='pause or resume the simulation (bridge 0.2.0+)')
    pause.add_argument('state', choices=['on', 'off'])
    reload_ = sub.add_parser('reload', help='reload the scenario (bridge 0.3.0+)')
    reload_.add_argument('--no-keep-position', action='store_true')
    reload_.add_argument('--map-only', action='store_true', help='keep loaded structure models (bridge 0.4.0+)')
    shot = sub.add_parser('screenshot', help='queue a back-buffer capture (bridge 0.3.0+)')
    shot.add_argument('--path')
    shot.add_argument('--format', choices=['jpg', 'png'], default='jpg')
    shot.add_argument('--max-width', type=int, default=1600)
    sub.add_parser('last-screenshot')
    cam = sub.add_parser('camera', help='free-camera offset from the cab view (bridge 0.3.0+)')
    cam.add_argument('--x', type=finite, default=0.0)
    cam.add_argument('--y', type=finite, default=0.0)
    cam.add_argument('--z', type=finite, default=0.0)
    cam.add_argument('--yaw', type=finite, default=0.0)
    cam.add_argument('--pitch', type=finite, default=0.0)
    cam.add_argument('--zoom', type=finite, default=1.0)
    cam.add_argument('--reset', action='store_true')
    fcam = sub.add_parser('fcam', help='free camera without the cab panel (bridge 0.4.0+)')
    fcam.add_argument('distance_m', type=finite, nargs='?')
    fcam.add_argument('--delta', type=finite)
    fcam.add_argument('--station')
    fcam.add_argument('--offset', type=finite)
    for opt in ('x', 'y', 'yaw', 'pitch', 'zoom'):
        fcam.add_argument('--' + opt, type=finite)
    fcam.add_argument('--track')
    fcam.add_argument('--show-panel', action='store_true')
    fcam.add_argument('--show-overlays', action='store_true')
    fcam.add_argument('--no-move-train', action='store_true')
    fcam.add_argument('--reset', action='store_true')
    sub.add_parser('stations')
    claim = sub.add_parser('claim', help='reserve BVE (bridge 0.5.0+); give --owner')
    claim.add_argument('--ttl', type=finite)
    claim.add_argument('--force', action='store_true')
    release = sub.add_parser('release')
    release.add_argument('--force', action='store_true')
    sub.add_parser('load-errors')
    dialog = sub.add_parser('load-dialog')
    dialog.add_argument('action', choices=['continue', 'abort'])
    policy = sub.add_parser('load-policy')
    policy.add_argument('policy', choices=['never', 'known', 'always'])
    sub.add_parser('memory')
    tm = sub.add_parser('time', help='set the game clock HH:MM[:SS] (bridge 0.6.0+)')
    tm.add_argument('time')
    lt = sub.add_parser('light', help='preview light: map|night|dusk|overcast|bright (bridge 0.6.0+)')
    lt.add_argument('preset', nargs='?')
    dr = sub.add_parser('draw-range', help='extend structure blocks (bridge 0.6.0+)')
    dr.add_argument('--front', type=finite)
    dr.add_argument('--back', type=finite)
    dr.add_argument('--reset', action='store_true')
    sg = sub.add_parser('signals')
    sg.add_argument('--ahead', type=int, default=5)
    pf = sub.add_parser('perf')
    pf.add_argument('--window', type=finite, default=2.0)
    pr = sub.add_parser('profile', help='rendering profile (bridge 0.7.0+)')
    pr.add_argument('action', choices=['start', 'cut', 'stop', 'report'])
    pr.add_argument('--detail', choices=['frame', 'block', 'model'], default='frame')
    pr.add_argument('--max-seconds', type=finite, default=60.0)
    pr.add_argument('--max-frames', type=int, default=3600)
    pr.add_argument('--label')
    pr.add_argument('--section', choices=['summary', 'models', 'blocks'], default='summary')
    pr.add_argument('--sort')
    pr.add_argument('--top', type=int, default=15)
    rs = sub.add_parser('resources', help='models, meshes, textures and 25 m blocks (bridge 0.7.0+)')
    rs.add_argument('kind', nargs='?', choices=['summary', 'models', 'blocks', 'textures'], default='summary')
    rs.add_argument('--sort')
    rs.add_argument('--top', type=int, default=15)
    rs.add_argument('--from', dest='from_m', type=finite)
    rs.add_argument('--to', dest='to_m', type=finite)
    rs.add_argument('--find-duplicates-ms', type=finite, default=0.0)
    rs.add_argument('--export', action='store_true')
    ms = sub.add_parser('memory-snapshot', help='record memory under a label (bridge 0.7.0+)')
    ms.add_argument('label', nargs='?', default='')
    ms.add_argument('--resources', action='store_true')
    ms.add_argument('--objects', action='store_true', help='also find what still refers to closed scenarios; can take 10 s, so use it with --timeout 25')
    md = sub.add_parser('memory-diff', help='compare two snapshots, or list them (bridge 0.7.0+)')
    md.add_argument('before', type=int, nargs='?')
    md.add_argument('after', type=int, nargs='?')
    sub.add_parser('system-counters', help='.NET and GPU counters of Windows (bridge 0.7.0+); call twice')
    ar = sub.add_parser('auto-run', help='drive by itself and record the ride (bridge 0.8.0+)')
    ar.add_argument('action', choices=['start', 'status', 'stop', 'report'])
    ar.add_argument('--mode', choices=['plan', 'record', 'replay'])
    ar.add_argument('--until-station')
    ar.add_argument('--until', dest='until_m', type=finite, help='end at this distance [m]')
    ar.add_argument('--fast-forward', action='store_const', const=True)
    ar.add_argument('--not-on-time', dest='on_time', action='store_const', const=False, help='as fast as allowed')
    ar.add_argument('--arrive-early', dest='arrive_early_s', type=finite)
    ar.add_argument('--max-speed', dest='max_speed_kmh', type=finite)
    ar.add_argument('--margin', dest='margin_kmh', type=finite)
    ar.add_argument('--deceleration', dest='deceleration_kmh_s', type=finite)
    ar.add_argument('--air-brake-below', dest='air_brake_below_kmh', type=finite, help='speed at which the electric brake hands over to the air brake [km/h], 0 = none')
    ar.add_argument('--air-brake-fill', dest='air_brake_fill_s', type=finite, help='seconds until the air brake is fully up')
    ar.add_argument('--air-brake', choices=['keep', 'auto'], help='auto = back to the data of the vehicle')
    ar.add_argument('--atc', choices=['follow', 'ahead'])
    ar.add_argument('--atc-speed-panel', type=int)
    ar.add_argument('--notches', help='with --mode replay: path of a notches.csv')
    ar.add_argument('--label')
    ar.add_argument('--section', choices=['summary', 'stations', 'events', 'samples'])
    ar.add_argument('--event')
    ar.add_argument('--from', type=int)
    ar.add_argument('--from-m', type=finite, help='with --section samples')
    ar.add_argument('--to-m', type=finite)
    ar.add_argument('--count', type=int)
    mt = sub.add_parser('model-trial', help='show edited .x files without a reload (bridge 0.8.0+)')
    mt.add_argument('action', choices=['load', 'load-changed', 'show', 'hide', 'remove', 'list'])
    mt.add_argument('--structure')
    mt.add_argument('--path', help='the .x file that the scenario read, instead of --structure')
    mt.add_argument('--file', help='with load: show this other .x file')
    mt.add_argument('--original', action='store_true', help='with show: draw the originals for a moment')
    df = sub.add_parser('diff')
    df.add_argument('before')
    df.add_argument('after')
    df.add_argument('--threshold', type=int, default=24)
    op = sub.add_parser('open', help='open a scenario in the running BVE (bridge 0.5.1+)')
    op.add_argument('path')
    op.add_argument('--auto-continue', choices=['never', 'known', 'always'], default='known')
    track = sub.add_parser('track')
    track.add_argument('--at', type=finite)
    track.add_argument('--range', type=finite)
    st = sub.add_parser('structures')
    st.add_argument('--from', dest='from_m', type=finite)
    st.add_argument('--to', dest='to_m', type=finite)
    st.add_argument('--limit', type=int)
    args = parser.parse_args(argv)
    try:
        if not 0.1 <= args.timeout <= 25:
            raise ValueError('timeout must be 0.1–25 seconds')
        fields = {}
        command = args.command
        if command == 'goto':
            given = [v is not None for v in (args.distance_m, args.delta, args.station)]
            if sum(given) != 1:
                raise ValueError('give exactly one of distance, --delta, --station')
            if args.distance_m is not None:
                if abs(args.distance_m) > 10_000_000:
                    raise ValueError('distance outside supported numeric range')
                fields = dict(distance_m=args.distance_m)
            elif args.delta is not None:
                fields = dict(delta_m=args.delta)
            else:
                fields = dict(station=int(args.station) if args.station.isdigit() else args.station)
                if args.offset is not None:
                    fields['offset_m'] = args.offset
            fields['stop'] = not args.keep_speed
            if args.legacy and args.distance_m is None:
                raise ValueError('--legacy supports only an absolute distance')
        elif command == 'speed':
            if abs(args.speed_kmh) > 500:
                raise ValueError('speed outside supported numeric range')
            fields = dict(speed_kmh=args.speed_kmh)
        elif command == 'pause':
            fields = dict(paused=args.state == 'on')
        elif command == 'reload':
            fields = dict(keep_position=not args.no_keep_position, structures=not args.map_only)
        elif command == 'screenshot':
            fields = dict(format=args.format, max_width=args.max_width)
            if args.path:
                fields['path'] = args.path
        elif command == 'last-screenshot':
            command = 'last_screenshot'
        elif command in ('claim', 'release'):
            if not args.owner:
                raise ValueError('--owner is required')
            fields = dict(force=args.force)
            if command == 'claim' and args.ttl is not None:
                fields['ttl_s'] = args.ttl
        elif command == 'time':
            fields = dict(time=args.time)
        elif command == 'light':
            fields = dict(preset=args.preset) if args.preset else {}
        elif command == 'draw-range':
            command = 'draw_range'
            if args.reset:
                fields = dict(reset=True)
            else:
                fields = {k: v for k, v in (('front_m', args.front), ('back_m', args.back)) if v is not None}
        elif command == 'signals':
            fields = dict(ahead=args.ahead)
        elif command == 'perf':
            fields = dict(window_s=args.window)
        elif command == 'profile':
            command = 'profile_' + args.action
            if args.action == 'start':
                fields = dict(detail=args.detail, max_seconds=args.max_seconds, max_frames=args.max_frames)
                if args.label:
                    fields['label'] = args.label
            elif args.action == 'report':
                fields = dict(section=args.section, top=args.top)
                if args.sort:
                    fields['sort'] = args.sort
        elif command == 'resources':
            command = 'resource_stats'
            fields = dict(kind=args.kind, top=args.top, export=args.export, hash_budget_ms=args.find_duplicates_ms)
            for key in ('sort', 'from_m', 'to_m'):
                if getattr(args, key) is not None:
                    fields[key] = getattr(args, key)
        elif command == 'memory-snapshot':
            command, fields = 'memory_snapshot', dict(label=args.label, resources=args.resources)
            if args.objects:
                fields['objects'] = True
        elif command == 'memory-diff':
            if (args.before is None) != (args.after is None):
                raise ValueError('give two snapshot ids, or none to list them')
            command = 'memory_snapshots' if args.before is None else 'memory_diff'
            fields = {} if args.before is None else {'from': args.before, 'to': args.after}
        elif command == 'system-counters':
            command = 'system_counters'
        elif command == 'auto-run':
            command = 'auto_run_' + args.action
            names = {'start': ('mode', 'until_station', 'until_m', 'fast_forward', 'on_time', 'arrive_early_s', 'max_speed_kmh', 'margin_kmh',
                               'deceleration_kmh_s', 'air_brake_below_kmh', 'air_brake_fill_s', 'air_brake', 'atc', 'atc_speed_panel', 'notches', 'label'),
                     'report': ('section', 'event', 'from', 'count', 'from_m', 'to_m')}.get(args.action, ())
            fields = {k: getattr(args, k) for k in names if getattr(args, k) is not None}
            if fields.get('until_station', '').isdigit():
                fields['until_station'] = int(fields['until_station'])
            if 'notches' in fields:
                fields['notches'] = os.path.abspath(fields['notches'])
        elif command == 'model-trial':
            command, fields = 'model_trial', dict(action=args.action.replace('-', '_'))
            if args.action == 'show':
                fields['visible'] = not args.original
            if args.structure:
                fields['structure'] = args.structure
            for key in ('path', 'file'):
                if getattr(args, key):
                    fields[key] = os.path.abspath(getattr(args, key))
        elif command == 'diff':
            fields = dict(before=os.path.abspath(args.before), after=os.path.abspath(args.after), threshold=args.threshold)
        elif command == 'open':
            command, fields = 'open_scenario', dict(path=os.path.abspath(args.path), auto_continue=args.auto_continue)
        elif command == 'load-errors':
            command = 'load_errors'
        elif command == 'load-dialog':
            command, fields = 'load_dialog', dict(action=args.action)
        elif command == 'load-policy':
            command, fields = 'load_policy', dict(policy=args.policy)
        elif command == 'camera':
            fields = dict(reset=True) if args.reset else dict(x_m=args.x, y_m=args.y, z_m=args.z, yaw_deg=args.yaw,
                                                              pitch_deg=args.pitch, zoom=args.zoom)
        elif command == 'fcam':
            if args.reset:
                fields = dict(reset=True)
            else:
                names = dict(distance_m='distance_m', delta='delta_m', offset='offset_m', x='x_m', y='y_m',
                             yaw='yaw_deg', pitch='pitch_deg', zoom='zoom')
                fields = {wire: getattr(args, attr) for attr, wire in names.items() if getattr(args, attr) is not None}
                if args.station is not None:
                    fields['station'] = int(args.station) if args.station.isdigit() else args.station
                if args.track:
                    fields['track'] = args.track
                fields['hide_panel'] = not args.show_panel
                fields['hide_overlays'] = not args.show_overlays
                fields['move_train'] = not args.no_move_train
        elif command == 'track':
            if args.at is not None:
                fields['distance_m'] = args.at
            if args.range is not None:
                fields['other_range_m'] = args.range
        elif command == 'structures':
            for key in ('from_m', 'to_m', 'limit'):
                if getattr(args, key) is not None:
                    fields[key] = getattr(args, key)
        if args.owner and not args.legacy:
            fields['owner'] = args.owner
        if args.legacy:
            result = legacy_send(command, **fields)
        else:
            result = request(command, timeout=args.timeout, **fields)
        print(json.dumps(result, ensure_ascii=False, allow_nan=False))
        return 0 if result.get('ok') is True else (3 if result.get('sent') else 1)
    except TimeoutError as exc:
        print(json.dumps(dict(ok=False, code='TIMEOUT', error=str(exc)), ensure_ascii=False))
        return 2
    except (OSError, ValueError) as exc:
        code = 'CONNECTION' if isinstance(exc, OSError) else 'BAD_ARGUMENT'
        print(json.dumps(dict(ok=False, code=code, error=str(exc)), ensure_ascii=False))
        return 2


if __name__ == '__main__':
    sys.exit(main())
