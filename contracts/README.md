# Tract contracts

Evidence only carries SHA-256 fingerprints, never plaintext credentials. The ledger has
contained a real API key and endpoint, and the evidence JSONL is uploaded as a CI artifact,
so tests hash configured values and translation text before publishing them.

Field names and types live in `tract-evidence-fields.json`. The C# test helper and the
TRX converter both read that file; add or rename a field there once rather than editing two
allowlists. Numeric measurements are evidence values, not hashes, and must not carry
credentials.
