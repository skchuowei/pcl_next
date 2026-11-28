#!/bin/sh
set -eu

mkdir -p dist
cp server.js run.sh dist/
chmod 755 dist/run.sh
