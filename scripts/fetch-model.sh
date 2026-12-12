#!/usr/bin/env bash
# Fetches the embedding model that scores the feed's posts into the folder
# given: all-MiniLM-L6-v2 (Apache-2.0), as the sentence-transformers project
# publishes it on Hugging Face, in ONNX with 8-bit weights. The files are
# taken from one commit of that repository and checked against the hashes
# below, so a build gets these bytes or fails.
#
# The image build runs this, and so does the workflow before the tests.
set -euo pipefail

folder="${1:?usage: fetch-model.sh <folder>}"
source="https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/resolve/1110a243fdf4706b3f48f1d95db1a4f5529b4d41"

mkdir -p "$folder"
curl --fail --silent --show-error --location --retry 3 -o "$folder/model_quint8_avx2.onnx" "$source/onnx/model_quint8_avx2.onnx"
curl --fail --silent --show-error --location --retry 3 -o "$folder/vocab.txt" "$source/vocab.txt"

(cd "$folder" && sha256sum --check --strict - <<'SUMS'
b941bf19f1f1283680f449fa6a7336bb5600bdcd5f84d10ddc5cd72218a0fd21  model_quint8_avx2.onnx
07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3  vocab.txt
SUMS
)
