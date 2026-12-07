# Conventions

- **Language:** Everything in this repository is written in English: code, identifiers, comments, log and error messages, Kubernetes condition messages and events, CRD descriptions, manifests, scripts, documentation and commit messages.
- **C# style:** Allman braces, every brace on its own line, including single-line blocks. Configured in `.editorconfig`.
- **YAML:** block style, one key per line, no inline `{ key: value }` maps.
- **CRDs:** generated from the entities with `dotnet kubeops generate operator` (see README). Do not edit `deploy/crds/` by hand.
- **Tests:** `dotnet test --solution SnatIpOperator.slnx` must pass before pushing.
