# Runbook: rolling back a bad artifact publish

**When:** a published build is broken, is the wrong file, or turns out to be malicious after it passed the scan.

**What can't happen:** a published build is never overwritten or deleted. Artifacts are content-addressed (`sha256/…`) under an R2 bucket lock, and `builds` is insert-only (`AGENTS.md` §5.2). Owners who downloaded a build keep it (P3). So a rollback is always "publish a better one and stop offering the bad one", never "replace the bytes".

1. **Broken or wrong build** (the developer's call):
   - The developer uploads a fixed build with a new version. Once it's promoted it becomes the current one for that OS, and libraries offer it first.
   - If nobody has downloaded the bad build yet, the developer can **withdraw** it on `/developer/builds` (#103). It drops out of libraries and downloads, can be restored for 30 days, and each step is a ledger row. A build anyone downloaded can't be withdrawn.
2. **Malicious build:**
   - Ask the developer to delist the title (`/developer/titles`) and publish a clean build. Operators can't delist or block a build yet; that's #249, and until then this step depends on the developer.
   - If the developer won't or can't, and it's urgent, the only lever today is configuration: take downloads offline for everyone (clear `r2-access-key-id` from `APP_SECRETS_READY_<ENV>` and apply; downloads then fail closed). That stops every download, so use it for hours, not days.
   - Tell owners by email, through the developer, with the SHA-256 of the bad file.
   - Report the file to Defender (it adds it to the signatures) and review the developer's other uploads.
3. **Manifest mismatch** (CI or the upload checks found bytes that don't match the signed manifest): promotion already refuses it. Nothing was published; the upload shows in `/operator` as an upload review.

**Exercised:** withdraw and restore are covered by `LibraryPageTests`. The malicious-build path waits on #249.
