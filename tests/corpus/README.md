# Read-only corpus

One case per line: `-` must be refused on a read-only tool, `+` must be allowed. `\n`, `\r`, `\0`, `\\` and `\uXXXX` are escapes; `#` starts a comment line.
The unit tests run every line through layer 1. The integration tests also run them against the real engines.
