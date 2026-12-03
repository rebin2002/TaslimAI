#!/bin/sh
set -eu
dotnet test apps/api.Tests/Taslim.Api.Tests.csproj -c Release --no-build --filter 'FullyQualifiedName~MovieStudioConcurrentIdempotencyTests' --results-directory /tmp/clip-results --logger 'trx;LogFileName=clip.trx'
python3 - <<'PY'
from xml.etree import ElementTree as ET
from pathlib import Path
root = ET.parse('/tmp/clip-results/clip.trx').getroot()
results = root.findall('.//{*}UnitTestResult')
if len(results) != 4 or any(r.get('outcome') != 'Passed' for r in results):
    raise RuntimeError('Expected four passing network tests')
for result in results:
    print('PASS', result.get('testName'), flush=True)
path = Path('/tmp/clip-readiness')
path.mkdir()
(path / 'qualified').write_text('passed\n')
PY
exec python3 -m http.server "${PORT:-8080}" --bind 0.0.0.0 --directory /tmp/clip-readiness
