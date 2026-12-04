"""Allow the package to be executed with `python -m gridsight_pipeline`."""

import sys
from gridsight_pipeline.cli import main


if __name__ == "__main__":
    sys.exit(main())
