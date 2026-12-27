# Traverse policy experiments

These research tools use Hollow Knight Vision's schema-17 observation contract and nine discrete controller heads. The experiments compare how policies generalize from the ordinary King's Pass entrance to playable Dirtmouth. Training courses, demonstration archives, models, receipts, and machine-specific launch settings are supplied locally.

The four-cell experiment crosses full and compact inputs with dense and split networks. The compact projection selects 229 of the 828 observation values, keeping motion features across four frames and the current terrain features. The second set of experiments compares eight alternative compact architectures against the two-layer dense control.

## Offline tests

Use Python with NumPy, PyTorch, Gymnasium, and Stable-Baselines3 installed. Run these commands from the repository root.

```sh
python -B experiments/traverse_2x2/test_experiment.py
python -B -m unittest discover -s experiments/traverse_campaign -p test_variants.py -v
```

The tests use synthetic observations to check the input layout, the action distributions and PPO updates, and the feature extractors. They require no game or trained model.

## Local artifacts

Set `TRAVERSE_RUN` to a private directory to choose where the four-cell scripts read and write results. For behavior cloning, put `manifest.json` and its recordings in `$TRAVERSE_RUN/recordings`. Each manifest split is a list of entries with a local `file`, its `sha256`, the number of `decisions`, and the source `actorGeneration`. Each NPZ contains `obs` with 828 finite values per row and `actions` with nine integer choices per row. Keep training and validation actor generations disjoint.

```sh
python -B experiments/traverse_2x2/clone.py
```

`benchmark.py` compares local checkpoints from the completed four-cell experiment. `score.py --final` checks and scores an existing examination archive. If its plan pins a different copy of the training scripts, point `TRAVERSE_RECORDED_SOURCE` at that copy. The scorer verifies those files and the locally referenced game inputs and checkpoint hashes before producing the final report.

SimBa requires normalization statistics computed on the verified training split. Supply a trusted manifest digest and an unused destination. Keep the generated module local.

```sh
python -B experiments/traverse_campaign/fit_simba.py \
  "$TRAVERSE_RUN/recordings" experiments/traverse_campaign/variants/simba.py \
  --manifest-sha256 "$MANIFEST_SHA256"
```

The network factory in `traverse_campaign/architectures.py` provides the compact control, wide, funnel, expansion, temporal CNN, set attention, SimBa, spatial CNN, and damage-prediction auxiliary variants. SimBa uses the local fitted module. The live collectors and queue require the operator's own licensed game, authored map, and safety configuration.
