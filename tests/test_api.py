import argparse
import json
import os
import socket
import struct
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import zlib
from pathlib import Path


def call(base, method, path, body=None, headers=None, timeout=35):
    hdrs = dict(headers or {})
    data = None
    if body is not None:
        data = json.dumps(body, ensure_ascii=False).encode('utf-8')
        hdrs.setdefault('Content-Type', 'application/json; charset=utf-8')
    req = urllib.request.Request(base + path, data=data, headers=hdrs, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return resp.status, dict(resp.headers), resp.read()
    except urllib.error.HTTPError as e:
        return e.code, dict(e.headers), e.read()


def as_json(body):
    return json.loads(body.decode('utf-8'))


def make_png(width, height, path):
    rows = []
    for y in range(height):
        row = bytearray([0])
        for x in range(width):
            row.extend((50, 100, 150))
        rows.append(bytes(row))
    def chunk(name, payload):
        return struct.pack('>I', len(payload)) + name + payload + struct.pack('>I', zlib.crc32(name + payload) & 0xffffffff)
    png = b'\x89PNG\r\n\x1a\n'
    png += chunk(b'IHDR', struct.pack('>IIBBBBB', width, height, 8, 2, 0, 0, 0))
    png += chunk(b'IDAT', zlib.compress(b''.join(rows), 9))
    png += chunk(b'IEND', b'')
    Path(path).write_bytes(png)


def check(condition, label):
    if condition:
        print('PASS ' + label)
    else:
        print('FAIL ' + label)
        raise AssertionError(label)


def wait_health(base, timeout=12):
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            status, _, body = call(base, 'GET', '/health', timeout=2)
            if status == 200:
                return as_json(body)
        except Exception:
            pass
        time.sleep(0.2)
    raise RuntimeError('API did not become healthy')


def free_port():
    s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    s.bind(('127.0.0.1', 0))
    port = s.getsockname()[1]
    s.close()
    return port


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--base', default='http://127.0.0.1:5187')
    ap.add_argument('--original', required=True, help='original photo corresponding to the current PixCake preview')
    ap.add_argument('--spawn', action='store_true', help='start PixCakeMemExport.Api.exe on a free localhost port')
    ap.add_argument('--exe', default=None, help='API executable used with --spawn (defaults to repository root)')
    ap.add_argument('--interval-ms', type=int, default=500)
    ap.add_argument('--templates', default=None, help='override the watermark reference cache directory')
    args = ap.parse_args()
    base = args.base.rstrip('/')
    proc = None
    temp_file = None
    session_id = None
    temp_session_id = None
    try:
        if args.spawn:
            port = free_port()
            base = 'http://127.0.0.1:' + str(port)
            exe = Path(args.exe).resolve() if args.exe else Path(__file__).resolve().parent.parent / 'PixCakeMemExport.Api.exe'
            if not exe.is_file():
                raise RuntimeError('missing built exe: ' + str(exe))
            cmd = [str(exe), '--listen', base + '/']
            if args.templates:
                cmd.extend(['--templates', args.templates])
            proc = subprocess.Popen(cmd, cwd=str(exe.parent), stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        health = wait_health(base)
        check(health.get('ok') is True and health.get('version') == '3.2.5', 'health endpoint')
        status, _, body = call(base, 'GET', '/')
        check(status == 200 and 'endpoints' in as_json(body), 'root endpoint')
        status, _, body = call(base, 'GET', '/not-found')
        check(status == 404 and as_json(body).get('error') == 'not_found', 'unknown route is 404 JSON')
        status, _, body = call(base, 'POST', '/v1/sessions', {'originalPath': str(Path(args.original) / 'missing.jpg')})
        check(status == 400 and as_json(body).get('error') == 'original_not_found', 'missing original is 400')
        status, _, body = call(base, 'POST', '/v1/sessions', {'originalPath': args.original, 'thresholdPercent': 0})
        check(status == 400 and as_json(body).get('error') == 'invalid_argument', 'invalid threshold is 400')

        status, _, body = call(base, 'POST', '/v1/sessions', {'originalPath': args.original, 'intervalMs': args.interval_ms, 'waitMs': 30000}, timeout=45)
        payload = as_json(body)
        check(status == 201 and payload.get('state') == 'ready', 'live session reaches ready')
        session_id = payload['id']
        check(isinstance(payload.get('scanProgress'), int) and 0 <= payload.get('scanProgress') <= 100 and bool(payload.get('scanProgressText')), 'scan progress fields are exposed')
        image_meta = payload.get('image')
        check(isinstance(image_meta, dict) and image_meta.get('width', 0) > 0, 'session reports image metadata')
        check(image_meta.get('byteLength', 0) > 1000 and len(image_meta.get('etag', '')) > 10, 'session reports PNG size and ETag')

        # The worker must keep re-scanning (not just return the first cached result).
        initial_scan = payload.get('lastScanAt')
        repeated = False
        deadline = time.time() + 25
        while time.time() < deadline:
            time.sleep(0.4)
            st, _, sb = call(base, 'GET', '/v1/sessions/' + session_id, timeout=5)
            snap = as_json(sb)
            if st == 200 and snap.get('lastScanAt') not in (None, initial_scan) and snap.get('state') == 'ready':
                repeated = True
                check(snap.get('image', {}).get('sha256') == image_meta.get('sha256'), 'repeated scan keeps the same clean image identity')
                break
        check(repeated, 'monitor loop performs repeated scans')

        status, headers, body = call(base, 'GET', f'/v1/sessions/{session_id}/image?waitMs=15000', timeout=25)
        check(status == 200 and headers.get('Content-Type', '').startswith('image/png'), 'image endpoint returns image/png')
        check(body[:8] == b'\x89PNG\r\n\x1a\n', 'image endpoint returns a PNG signature')
        width, height = struct.unpack('>II', body[16:24])
        check(width == image_meta['width'] and height == image_meta['height'], 'PNG dimensions match metadata')
        check(len(body) == image_meta['byteLength'], 'PNG byte length matches metadata')
        check(headers.get('ETag') == image_meta['etag'], 'PNG ETag matches metadata')
        check(headers.get('X-Image-Sha256') == image_meta['sha256'], 'PNG pixel SHA header matches metadata')
        check(headers.get('Access-Control-Allow-Origin') == '*', 'CORS header present')
        status, headers2, _ = call(base, 'GET', f'/v1/sessions/{session_id}/image', headers={'If-None-Match': image_meta['etag']})
        check(status == 304, 'If-None-Match returns 304')

        status, _, body = call(base, 'GET', '/v1/sessions/' + session_id)
        check(status == 200 and as_json(body).get('id') == session_id, 'session detail endpoint')
        status, _, body = call(base, 'GET', '/v1/sessions')
        listed = as_json(body).get('sessions', [])
        check(any(s.get('id') == session_id for s in listed), 'session list contains live session')

        # A valid but unrelated image lets us exercise the not-ready path deterministically.
        fd, temp_file = tempfile.mkstemp(suffix='.png', prefix='pixcake-api-test-')
        os.close(fd)
        make_png(96, 96, temp_file)
        status, _, body = call(base, 'POST', '/v1/sessions', {'originalPath': temp_file, 'intervalMs': 2000})
        temp_session = as_json(body)
        check(status == 201 and temp_session.get('image') is None, 'new unrelated session starts without an image')
        temp_session_id = temp_session['id']
        status, _, body = call(base, 'GET', f'/v1/sessions/{temp_session_id}/image', timeout=5)
        check(status == 409 and as_json(body).get('error') == 'image_not_ready', 'not-ready image is 409')
        status, _, _ = call(base, 'DELETE', f'/v1/sessions/{temp_session_id}', body=None)
        check(status == 204, 'delete unrelated session is 204')
        temp_session_id = None

        status, _, _ = call(base, 'DELETE', '/v1/sessions/' + session_id, body=None)
        check(status == 204, 'delete live session is 204')
        session_id = None
        status, _, body = call(base, 'GET', '/v1/sessions/' + payload['id'])
        check(status == 404 and as_json(body).get('error') == 'session_not_found', 'deleted session is 404')
        print('ALL API TESTS PASSED')
        return 0
    finally:
        for sid in (temp_session_id, session_id):
            if sid:
                try: call(base, 'DELETE', '/v1/sessions/' + sid, timeout=5)
                except Exception: pass
        if temp_file:
            try: Path(temp_file).unlink()
            except Exception: pass
        if proc is not None:
            proc.terminate()
            try: proc.wait(timeout=5)
            except Exception:
                proc.kill()


if __name__ == '__main__':
    sys.exit(main())
