#!/bin/bash
cd "$(dirname "$0")/.."
bash tools/s3-modes.sh threads cycles threads-checked
FW=skip bash tools/s3-stress.sh t279 t281 t283 t290 t291
FW=skip bash tools/s3-modes.sh default naive checked plugins
