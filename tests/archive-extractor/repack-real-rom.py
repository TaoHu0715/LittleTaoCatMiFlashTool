import sys
import tarfile
from pathlib import Path

source = Path(sys.argv[1]).resolve()
output = Path(sys.argv[2]).resolve()
if output.exists():
    raise RuntimeError('Use a new archive path')
output.parent.mkdir(parents=True, exist_ok=True)
with tarfile.open(output, 'w', format=tarfile.GNU_FORMAT) as tar:
    for entry in sorted(source.rglob('*')):
        if not entry.is_file():
            continue
        tar.add(entry, arcname=(Path(source.name) / entry.relative_to(source)).as_posix(), recursive=False)
        print('Added', entry.name, entry.stat().st_size, flush=True)
print('Repacked actual extracted ROM files as GNU tar; no source files modified.', output, flush=True)
