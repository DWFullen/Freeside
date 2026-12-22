# Runbook: rolling back a bad artifact publish

**When:** a published build is broken, is the wrong file, or turns out to be malicious after it passed the scan.

**What can't happen:** a published build is never overwritten or deleted. Artifacts are content-addressed (`sha256/…`) under an R2 bucket lock, and `builds` is insert-only (`AGENTS.md` §5.2). Owners who downloaded a build keep it (P3). So a rollback is always "publish a better one and stop offering the bad one", never "replace the bytes".

1. **Broken or wrong build** (the developer's call):
   - The developer uploads a fixed build with a new version. Once it's promoted it becomes the current one for that OS, and libraries offer it first.
   - If nobody has downloaded the bad build yet, the developer can **withdraw** it on `/developer/builds` (#103). It drops out of libraries and downloads, can be restored for 30 days, and each step is a ledger row. A build anyone downloaded can't be withdrawn.
2. **Malicious build** (ADR 0016; only for a confirmed scan hit or a confirmed report):
   - Confirm it first: a scan hit that isn't a false positive, or reported behavior you reproduced. Nothing else allows a block.
   - In `/operator` → **Takedowns**, confirm with your passkey, then **Block as malware**: give the build's ID or SHA-256 (from the library row or `/builds/{id}/SHA256SUMS`), the code and a reason.
   - That one step stops every download of those bytes, hides them from libraries with a delete notice and the checksum, rejects re-uploads of the same bytes, puts the title on hold, and emails every owner with a confirmed address plus the developer. Each part is a ledger row with your name.
   - Report the file to Defender (it adds it to the signatures) and review the developer's other uploads. If the developer account may be compromised, follow [secret-compromise.md](secret-compromise.md) for the developer's keys.
   - Once the developer publishes a clean build, **lift the hold** so they can list again. The block stays.
   - **Wrong block:** **Unblock (false positive)** with a reason. Owners get the file back; the hold stays until you lift it.
   - Only if `/operator` itself is unavailable: take downloads offline for everyone (clear `r2-access-key-id` from `APP_SECRETS_READY_<ENV>` and apply; downloads then fail closed). Use it for hours, not days.
3. **Manifest mismatch** (CI or the upload checks found bytes that don't match the signed manifest): promotion already refuses it. Nothing was published; the upload shows in `/operator` as an upload review.

**Exercised:** withdraw and restore are covered by `LibraryPageTests`; hold, block and unblock by `TakedownTests`, and blocked re-uploads by `UploadChecksTests`. Not yet run by an operator against a deployed environment.
