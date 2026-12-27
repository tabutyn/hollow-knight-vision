"""Settings and evidence helpers for the portable Traverse experiments."""
import os
import sys
import json
import hashlib
from contextlib import contextmanager
from tempfile import TemporaryDirectory
from pathlib import Path

for key in ('OMP_NUM_THREADS','OPENBLAS_NUM_THREADS','MKL_NUM_THREADS','VECLIB_MAXIMUM_THREADS'):
    os.environ[key] = '1'
HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
OUT = Path(os.environ.get('TRAVERSE_RUN', REPO / 'artifacts/traverse-2x2')).resolve()
BOT = REPO / 'macos' / 'BotPython'
sys.path.insert(0, str(BOT))
CELLS = ('full_dense','compact_dense','full_split','compact_split')
HORIZON = 1700
STEPS = 1792
BUDGET = 21600
SEED = 116091
ROOM = 'entrance-exit'
COURSES = ('first-hazards-west-exit','middle-long-approach-exit','summit-final-takeoff-exit',
           'east-drop-approach-exit','middle-running-turn-exit','east-two-ledges-exit')
def read(p):
    return json.loads(Path(p).read_text())
def write(p, data):
    p = Path(p)
    tmp = p.with_name(p.name+'.tmp')
    tmp.write_text(json.dumps(data,allow_nan=False,indent=2)+'\n')
    tmp.replace(p)
def digest(p):
    return hashlib.sha256(Path(p).read_bytes()).hexdigest()
def win(e):
    return (e['scene']=='Town' and e['gameState']=='PLAYING' and e['heroAvailable']
            and e['health']>0 and e['previousPlayable']=='Tutorial_01'
            and e['noSave'] is True and e['invincible'] is False)
def natural(s):
    x,y=s['startXY']
    return (s['crossing']==ROOM and s['startHealth']==5 and not s['groundStart']
            and abs(x-34.5)<.25 and abs(y-11.408)<.25)


@contextmanager
def publish_dir(destination):
    """Publish a complete experiment artifact while leaving prior results in place."""
    destination.parent.mkdir(parents=True, exist_ok=True)
    if destination.exists():
        raise FileExistsError(destination)
    with TemporaryDirectory(dir=destination.parent) as directory:
        staged = Path(directory) / "result"
        staged.mkdir()
        yield staged
        staged.rename(destination)


def validate_splits(manifest):
    train, validation = manifest["train"], manifest["validation"]
    if not train or not validation:
        raise ValueError("Both demonstration splits are required")
    for key in ("actorGeneration", "sha256", "file"):
        if {row[key] for row in train} & {row[key] for row in validation}:
            raise ValueError(f"Overlapping demonstration splits: {key}")


def recording_path(folder, row):
    name = row["file"]
    if not isinstance(name, str) or Path(name).name != name or name in ("", ".", ".."):
        raise ValueError("Expected a local recording filename")
    path = folder / name
    if not path.is_file() or path.is_symlink() or digest(path) != row["sha256"]:
        raise ValueError(f"Missing or changed recording: {name}")
    return path
