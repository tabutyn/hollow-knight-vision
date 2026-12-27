"""Secondary cost diagnostic. Never opens a game or affects the selected round."""
from common import CELLS, OUT, digest, read, write
from policy import actor, encode, load, np, torch
import platform
import statistics
import time


@torch.inference_mode()
def run():
    report = read(OUT / 'comparison.json')
    generation = report['rounds']
    assert generation == read(OUT / 'shutdown.json')['g']
    root = OUT / 'rounds' / f'{generation:04d}'
    nets = {}
    for cell in CELLS:
        checkpoint = root / cell / 'model.pt'
        if digest(checkpoint) != report['modelHashes'][cell]:
            raise ValueError(f'Unexpected model for {cell}')
        nets[cell] = actor(load(checkpoint, cell, generation).policy).eval()

    # Identical 828-value observations, sampled evenly from the validation set.
    folder = OUT / 'recordings'
    if digest(folder / 'manifest.json') != read(OUT / 'plan.json')['recordings']:
        raise ValueError('Unexpected recording manifest')
    blocks = []
    for entry in read(folder / 'manifest.json')['validation']:
        path = folder / entry['file']
        if digest(path) != entry['sha256']:
            raise ValueError('Unexpected validation trajectory')
        with np.load(path, allow_pickle=False) as data:
            x = data['obs']
            blocks.append(x[np.linspace(0, len(x) - 1, 192, dtype=int)])
    frames = np.concatenate(blocks)
    np.random.default_rng(42).shuffle(frames)
    batches = np.array_split(frames, 12)

    def time_block(cell, rows):
        net = nets[cell]
        start = time.perf_counter_ns()
        for row in rows:
            x = encode(row, cell)
            logits = net(torch.from_numpy(x[None, :]))[0].numpy()
        elapsed = time.perf_counter_ns() - start
        assert logits.shape == (20,) and np.isfinite(logits).all()
        return elapsed / (1000 * len(rows))

    for cell in CELLS:
        time_block(cell, frames[:128])
    times = {c: [] for c in CELLS}
    for i, rows in enumerate(batches):
        shift = i % len(CELLS)
        for cell in CELLS[shift:] + CELLS[:shift]:
            times[cell].append(time_block(cell, rows))
    result = dict(generation=generation, models=report['modelHashes'],
                  platform=platform.machine(), torch=str(torch.__version__),
                  threads=torch.get_num_threads(), observationsEach=len(frames),
                  medianMicros={k: round(statistics.median(v), 2) for k, v in times.items()},
                  blockMeanMicros=times,
                  scope='Batch size one, projection from 828 values through CPU actor logits only')
    write(OUT / 'inference.json', result)
    print(result['scope'], result['medianMicros'])


if __name__ == '__main__':
    run()
