#!/usr/bin/env python3
import argparse
import json
import socket
import struct
import subprocess
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path


def request(base, method, path, body=None, headers=None, timeout=35):
    hdrs = dict(headers or {})
    data = None
    if body is not None:
        data = json.dumps(body, ensure_ascii=False).encode('utf-8')
        hdrs.setdefault('Content-Type', 'application/json; charset=utf-8')
    req = urllib.request.Request(base + path, data=data, headers=hdrs, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return resp.status, dict(resp.headers), resp.read()
    except urllib.error.HTTPError as err:
        return err.code, dict(err.headers), err.read()


def as_json(body):
    return json.loads(body.decode('utf-8'))


def check(condition, label):
    if not condition:
        raise AssertionError(label)
    print('PASS ' + label)


def free_port():
    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    sock.bind(('127.0.0.1', 0))
    port = sock.getsockname()[1]
    sock.close()
    return port


def wait_health(base, timeout=15):
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            status, _, body = request(base, 'GET', '/health', timeout=2)
            if status == 200:
                return as_json(body)
        except Exception:
            pass
        time.sleep(0.2)
    raise RuntimeError('API did not become healthy')


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--spawn', action='store_true')
    parser.add_argument('--exe', default=None)
    parser.add_argument('--base', default='http://127.0.0.1:5187')
    parser.add_argument('--original', required=True)
    parser.add_argument('--interval-ms', type=int, default=600)
    args = parser.parse_args()

    base = args.base.rstrip('/')
    proc = None
    session_id = None
    try:
        if args.spawn:
            if not args.exe:
                raise RuntimeError('--exe is required with --spawn')
            exe = Path(args.exe).resolve()
            port = free_port()
            base = 'http://127.0.0.1:' + str(port)
            proc = subprocess.Popen([str(exe), '--listen', base + '/'], cwd=str(exe.parent),
                                    stdout=subprocess.PIPE, stderr=subprocess.PIPE)

        health = wait_health(base)
        check(health.get('ok') is True, 'health is ok')
        check(health.get('version') == '3.2.13', 'health version matches current release')
        check('templatesDirectory' not in health, 'removed template cache setting is absent from health')

        status, _, body = request(base, 'POST', '/v1/sessions',
                                  {'originalPath': args.original, 'intervalMs': args.interval_ms, 'waitMs': 30000})
        payload = as_json(body)
        check(status == 201 and payload.get('state') == 'ready',
              'live session reaches ready (HTTP %s, state=%s, message=%s)' % (status, payload.get('state'), payload.get('message')))
        check(payload.get('hookActive') is True or payload.get('hookActive') is False, 'hookActive boolean is exposed')
        session_id = payload['id']
        image = payload.get('image')
        check(isinstance(image, dict), 'session exposes image metadata')
        check(image.get('width', 0) > 0 and image.get('height', 0) > 0, 'image dimensions are reported')
        check(image.get('byteLength', 0) > 1000 and len(image.get('sha256', '')) == 64, 'image digest and PNG size are reported')
        check('watermarkRemoved' not in image and 'watermarkSource' not in image, 'removed watermark metadata is absent')

        initial_scan = payload.get('lastScanAt')
        repeated = False
        deadline = time.time() + 20
        while time.time() < deadline:
            time.sleep(0.4)
            st, _, sb = request(base, 'GET', '/v1/sessions/' + session_id, timeout=5)
            if st == 200:
                snap = as_json(sb)
                if snap.get('lastScanAt') not in (None, initial_scan):
                    repeated = True
                    check(snap.get('state') == 'ready', 'monitor loop keeps the session ready')
                    break
        check(repeated, 'monitor loop performs another scan')

        status, headers, body = request(base, 'GET', f'/v1/sessions/{session_id}/image?waitMs=15000', timeout=25)
        check(status == 200 and headers.get('Content-Type', '').startswith('image/png'), 'image endpoint returns PNG')
        check(body[:8] == b'\x89PNG\r\n\x1a\n', 'PNG signature is present')
        width, height = struct.unpack('>II', body[16:24])
        check(width == image['width'] and height == image['height'], 'PNG dimensions match metadata')
        check(headers.get('ETag') == image['etag'], 'ETag matches metadata')
        check(headers.get('X-Image-Sha256') == image['sha256'], 'image SHA header matches metadata')
        status, _, _ = request(base, 'GET', f'/v1/sessions/{session_id}/image', headers={'If-None-Match': image['etag']})
        check(status == 304, 'If-None-Match returns 304')

        status, _, _ = request(base, 'DELETE', '/v1/sessions/' + session_id)
        check(status == 204, 'session deletion returns 204')
        session_id = None
        print('ALL API REGRESSION TESTS PASSED')
        return 0
    finally:
        if session_id:
            try:
                request(base, 'DELETE', '/v1/sessions/' + session_id, timeout=5)
            except Exception:
                pass
        if proc is not None:
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except Exception:
                proc.kill()


if __name__ == '__main__':
    sys.exit(main())
