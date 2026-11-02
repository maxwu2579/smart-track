"""Frozen local packaging candidate; production routes only, never Fake routes."""
import argparse
import json
import sys
from urllib.parse import urlsplit

import uvicorn
from app.config import load_settings
from app.main import create_app


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--self-check', action='store_true')
    parser.add_argument('--port', type=int, default=18081)
    args = parser.parse_args()
    # Never consume the developer .env, enable internal Fake routes or bind externally.
    settings = load_settings(_env_file=None, environment='production',
        installation_id='local-package-candidate', host='127.0.0.1', port=args.port,
        internal_fake_scan_enabled=False, scanner_mode='fake')
    if settings.database_url:
        url = urlsplit(settings.database_url.get_secret_value())
        if url.hostname != '127.0.0.1' or url.path != '/smarttrack_local_candidate' or url.query:
            raise SystemExit('Candidate only permits the dedicated local smarttrack_local_candidate database.')
    app = create_app(settings)
    paths = sorted(app.openapi().get('paths', {}))
    if any('/internal/fake/' in p for p in paths):
        raise RuntimeError('Fake routes are forbidden in this package')
    if args.self_check:
        # Imports dynamic runtime dependencies without accessing a database or network.
        import psycopg
        import psycopg_binary
        import openpyxl
        print(json.dumps({'frozen': bool(getattr(sys, 'frozen', False)),
            'environment': settings.environment, 'host': settings.host,
            'database_configured': settings.database_url is not None, 'routes': paths}))
        return
    uvicorn.run(app, host='127.0.0.1', port=args.port, log_config=None,
        access_log=False, proxy_headers=False, loop='asyncio', http='h11', ws='none')


if __name__ == '__main__':
    main()
