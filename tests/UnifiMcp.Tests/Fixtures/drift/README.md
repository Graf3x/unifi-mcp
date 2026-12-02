Saved answers for `DriftTests`: the community mirror's commits, contents and compare answers (GitHub's REST API) and
Ubiquiti's version list and `llms.txt`, cut down to what the check reads. The shas are made up; the shapes are the real
ones as of 2026-12-01. One mirror file name holds an `@` mention and HTML, to check that no upstream text reaches the issue.

- Mirror head `aaaa…`; its `unifi-network` folder has 10.1.78 and 11.1.50 as pinned, 11.1.58 with a new blob, 11.1.61
  (new), 12.0.1 (new, with a sha that is no sha), 11.0.99 (known, served by another document), 9.5.21 (older than the bundle), and files that are no version.
- `compare-c1…` is `ahead` (10.1.78's commit is in main's history), `compare-c2…` is `identical`, and `compare-c3…` is
  `diverged` (11.1.58's commit left main's history). A commit with no saved answer gets 404, as an unknown commit does.
- The official list has 11.0.104 (the mirror lacks it), 11.1.50 (served today by a community copy), 11.0.97 and 9.0.120.
