"""Create a controlled second synthetic LAS survey from a baseline survey."""
from __future__ import annotations
import argparse
from pathlib import Path
import laspy
import numpy as np


def create_repeat_survey(baseline_path, output_path, *, seed=84, growth_fraction=0.35,
                         removal_fraction=0.08, new_fraction=0.08, growth_source_units=1.2):
    if not 0 <= growth_fraction <= 1 or not 0 <= removal_fraction < 1 or not 0 <= new_fraction <= 1:
        raise ValueError("Fractions must be between zero and one; removal_fraction must be less than one")
    source = Path(baseline_path)
    if not source.is_file():
        raise FileNotFoundError(source)
    baseline = laspy.read(source)
    rng = np.random.default_rng(seed)
    vegetation_indices = np.flatnonzero(np.isin(np.asarray(baseline.classification), [3, 4, 5]))
    remove_count = int(len(vegetation_indices) * removal_fraction)
    removed = rng.choice(vegetation_indices, size=remove_count, replace=False) if remove_count else np.array([], dtype=int)
    keep = np.ones(len(baseline.points), dtype=bool)
    keep[removed] = False
    current = baseline[keep]
    current_vegetation = np.flatnonzero(np.isin(np.asarray(current.classification), [3, 4, 5]))
    growth_count = int(len(current_vegetation) * growth_fraction)
    growth = rng.choice(current_vegetation, size=growth_count, replace=False) if growth_count else np.array([], dtype=int)
    current.z[growth] = np.asarray(current.z)[growth] + growth_source_units
    # Reclassify a small sample of current ground returns as new vegetation returns.
    # This keeps the LAS point format and header intact without relying on a version-specific
    # point-record concatenation API.
    ground_indices = np.flatnonzero(np.asarray(current.classification) == 2)
    new_count = min(int(len(vegetation_indices) * new_fraction), len(ground_indices))
    if new_count:
        new_indices = rng.choice(ground_indices, size=new_count, replace=False)
        current.classification[new_indices] = 5
        current.x[new_indices] = np.asarray(current.x)[new_indices] + rng.normal(0, 0.45, new_count)
        current.y[new_indices] = np.asarray(current.y)[new_indices] + rng.normal(0, 0.45, new_count)
        current.z[new_indices] = np.asarray(current.z)[new_indices] + rng.uniform(0.8, 2.0, new_count)
    destination = Path(output_path)
    destination.parent.mkdir(parents=True, exist_ok=True)
    current.write(destination)
    return destination, {
        "baseline_points": len(baseline.points), "current_points": len(current.points),
        "baseline_vegetation_points": len(vegetation_indices), "removed_returns": remove_count,
        "growth_adjusted_returns": growth_count, "new_synthetic_returns": new_count,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", type=Path, default=Path("sample-data/corridor_lidar_sample.las"))
    parser.add_argument("--output", type=Path, default=Path("sample-data/corridor_lidar_repeat.las"))
    parser.add_argument("--seed", type=int, default=84)
    parser.add_argument("--growth-fraction", type=float, default=0.35)
    parser.add_argument("--removal-fraction", type=float, default=0.08)
    parser.add_argument("--new-fraction", type=float, default=0.08)
    parser.add_argument("--growth-source-units", type=float, default=1.2)
    args = parser.parse_args()
    path, metrics = create_repeat_survey(args.baseline, args.output, seed=args.seed,
        growth_fraction=args.growth_fraction, removal_fraction=args.removal_fraction,
        new_fraction=args.new_fraction, growth_source_units=args.growth_source_units)
    print(f"Created repeat survey: {path}")
    for name, value in metrics.items():
        print(f"{name.replace('_', ' ').title()}: {value:,}")


if __name__ == "__main__":
    main()
