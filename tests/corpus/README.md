# Read-only corpus

One case per line: `-` must be refused on a read-only tool, `+` must be allowed. `\n`, `\r`, `\0`, `\\` and `\uXXXX` are escapes; `#` starts a comment line.
The unit tests run every line through layer 1. The integration tests also run them against the real engines.

# Masking corpus

`masking-<engine>.txt`: what strict masking (FR-10.5) does with one call. `-` must be refused with `MASKING_VIOLATION`, `*` must run and show only masked values, `+` must run. The escapes are the same.
The unit tests run every line on a hand-written catalog. The integration tests first run it on the real engine without masking, so that no line passes only by being invalid, and then through MeowQuery, where no made-up personal value may come out.
