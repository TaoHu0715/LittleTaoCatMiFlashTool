import hashlib
import sys
import tarfile
from pathlib import Path

archive = Path(sys.argv[1]).resolve()
output = Path(sys.argv[2]).resolve()
expected = set()
count = 0
with tarfile.open(archive, 'r|gz') as reader:
    for entry in reader:
        if not entry.isfile():
            continue
        name = entry.name.replace('\\', '/')
        path = output.joinpath(*Path(name).parts)
        if not path.is_relative_to(output):
            raise RuntimeError('Unexpected traversal entry')
        expected.add(path.relative_to(output).as_posix())
        if not path.is_file() or path.stat().st_size != entry.size:
            raise RuntimeError('Missing file or wrong size: ' + name)
        source = reader.extractfile(entry)
        if source is None:
            raise RuntimeError('No entry data: ' + name)
        with source, path.open('rb') as extracted:
            if hashlib.file_digest(source, 'sha256').digest() != hashlib.file_digest(extracted, 'sha256').digest():
                raise RuntimeError('SHA256 mismatch: ' + name)
        count += 1
        print('Verified', name, entry.size, flush=True)
actual = {p.relative_to(output).as_posix() for p in output.rglob('*') if p.is_file()}
if actual != expected:
    raise RuntimeError('File set mismatch')
print('PASS independent Python tarfile verification:', count, 'files match original archive by size and SHA256.', flush=True)
