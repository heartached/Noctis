#!/usr/bin/env bash
# Runs one part of the test suite: run-tests.sh <dotnet test filter>.
# Failed tests run again, up to twice, in a process of their own: the UI tests of a part share
# one headless app, so some fail only for what ran before them. One that fails three times fails.
set -euo pipefail
filter="$1"

# --blame-hang: a test with no progress for 20 minutes ends the run and is named in the log.
run_tests() {
  dotnet test tests/Noctis.Tests/Noctis.Tests.csproj -c Release -v minimal \
    --blame-hang --blame-hang-timeout 20m --blame-hang-dump-type none \
    --logger "trx;LogFileName=$1.trx" --results-directory test-results "${@:2}"
}
failed_in() {
  grep -o '<UnitTestResult [^>]*outcome="Failed"' "test-results/$1.trx" | grep -o 'testName="[^"]*"' | sed -e 's/^testName="//' -e 's/"$//' -e 's/(.*//' | sort -u
}

if run_tests run1 --filter "$filter"; then exit 0; fi
failed=$(failed_in run1 || true)
if [ -z "$failed" ]; then
  echo "::error::Tests failed but no failed test was found in the TRX (crash, hang or build error)."
  exit 1
fi
for attempt in 2 3; do
  echo "Retry $((attempt - 1)) of 2 for $(echo "$failed" | wc -l) failed test(s):"; echo "$failed"
  if run_tests "run$attempt" --no-build --filter "$(echo "$failed" | sed 's/^/FullyQualifiedName~/' | paste -sd'|' -)"; then exit 0; fi
  failed=$(failed_in "run$attempt" || true)
  if [ -z "$failed" ]; then
    echo "::error::The retry failed but no failed test was found in the TRX (crash or hang)."
    exit 1
  fi
done
echo "::error::Still failing after two retries:"; echo "$failed"
exit 1
