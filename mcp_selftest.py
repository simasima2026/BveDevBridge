"""Spawn bve_mcp.py like the Claude app does and call bve_status. Writes mcp-selftest-log.txt."""
import json, os, subprocess, sys
here = os.path.dirname(os.path.abspath(__file__))
msgs = [
    {'jsonrpc': '2.0', 'id': 1, 'method': 'initialize', 'params': {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': 'selftest', 'version': '0'}}},
    {'jsonrpc': '2.0', 'method': 'notifications/initialized'},
    {'jsonrpc': '2.0', 'id': 2, 'method': 'tools/list'},
    {'jsonrpc': '2.0', 'id': 3, 'method': 'tools/call', 'params': {'name': 'bve_status', 'arguments': {}}},
]
p = subprocess.run([sys.executable, os.path.join(here, 'bve_mcp.py')],
                   input=''.join(json.dumps(m) + '\n' for m in msgs).encode('utf-8'),
                   capture_output=True, timeout=20)
with open(os.path.join(here, 'mcp-selftest-log.txt'), 'w', encoding='utf-8') as f:
    f.write('python: %s\nexit: %s\n--- stdout\n%s\n--- stderr\n%s\n' % (
        sys.executable, p.returncode, p.stdout.decode('utf-8', 'replace'), p.stderr.decode('utf-8', 'replace')))
