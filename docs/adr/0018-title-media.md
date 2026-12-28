# ADR 0018: Title media are re-encoded in the worker with SkiaSharp and served from Freeside's own origin

| Field | Value |
|---|---|
| Status | Accepted (2026-12-28, under Doug's standing acceptance of recommendations that follow best practice) |
| Date | 2026-12-28 |
| Overrides | None |
| Sources | `project.md` §3.1, §5, §8; `AGENTS.md` §4.10, §5.2, §7.3, invariants 7 and 15; ADR 0004; issue [#205](https://github.com/DWFullen/Freeside/issues/205) |

## Context

- Store pages had no images. Every title needs a cover (feed cards, storefronts, the product page) and screenshots, each with alt text written by the developer (#205).
- Images are untrusted input from developers. The risks are the same as builds, scaled down: a file that isn't what it claims, malware, a decoder exploit, a decompression bomb, and privacy leaks in metadata such as EXIF GPS in a photo (*Documented*: EXIF can carry GPS coordinates, camera serials and timestamps).
- Checkout and store pages run under a strict CSP with no third-party hosts (`AGENTS.md` §4.10). Today `img-src` is `'self' data:`.
- Builds already go through a quarantine container, a Defender for Storage scan and a content-addressed publish to R2 (ADR 0004, #104 to #108). The web tier has read-only R2 credentials; only the worker can write.
- .NET has no image codecs of its own. The candidates (*Observed*, NuGet, 2026-12-28):
  - **SkiaSharp** 4.159.0, MIT. Wraps Google's Skia, whose PNG, JPEG (libjpeg-turbo) and WebP (libwebp) codecs are the ones Chrome ships and fuzzes continuously. Releases track Chrome milestones, so codec fixes arrive with them. Native code.
  - **ImageSharp** 3.x, Six Labors Split License: Apache 2.0 only for open-source or source-available projects and companies under $1M annual revenue, otherwise a paid licence. Fully managed, so memory-safe.
  - **Magick.NET** (Apache 2.0, ImageMagick) and **NetVips** (MIT wrapper, LGPL libvips): native, large, and ImageMagick's long CVE history in its many coders.

## Decision

1. **Accepted input.** PNG, JPEG or WebP, recognised from the bytes (`ImageTypes`), never the name or the browser's content type. At most 10 MB, at least 320 × 180 pixels, at most 8192 pixels on a side and 40 megapixels. The web tier checks type and size from the header in managed code and **never decodes** an image. One cover and up to 10 screenshots per title; alt text is required, one line, at most 250 characters.
2. **Quarantine and scan.** The web tier writes the original to the quarantine container at `media/{id}`, where Defender for Storage scans it like a build. A hit rejects it, deletes it and opens a review of the developer's uploads; a failed, unknown or overdue scan rejects it (fail closed, invariant 15). Media rejections for bad bytes count towards the same upload review as builds (#105).
3. **Re-encode in the worker only.** After a clean scan, the worker checks the quarantined bytes still hash to what the web tier recorded, decodes them with **SkiaSharp** into sRGB pixels, applies the EXIF orientation, and re-encodes **WebP** in two sizes: a full size fitting 1920 × 1920 (quality 90) and a thumbnail fitting 640 × 640 (quality 80). Only pixels survive: no EXIF, XMP, ICC profile or any other chunk of the original. An original that won't decode as the type its header claims is rejected as a violation. Animated originals keep their first frame.
4. **Publish content-addressed.** Both renditions are published through the existing `IArtifactPublisher` at `sha256/{hex}` in the artifact store (R2, ADR 0004), never over an existing object, before the row says they're published. Only then is the original deleted. Originals are never served.
5. **Serve from Freeside's own origin.** `GET /media/{sha256}.webp` reads the object with the web tier's read-only credentials and serves it as `image/webp` with `nosniff` and `Cross-Origin-Resource-Policy: same-origin`, so the CSP stays `img-src 'self'` and no page needs a third-party image host. An image follows its title's visibility: a General title's images are `public, max-age=31536000, immutable` (the address is the content); a Mature title's need the age gate and are cached privately; a draft, held, adult or delisted title's images are shown only to its developer, uncached. Removed images aren't served.
6. **A new cover replaces the old one** in the same transaction that publishes it. Removing or replacing media never deletes the published bytes; they are immutable like builds.
7. **Audit.** Every upload, rejection, publication, removal, alt-text change and reorder is a ledger row (invariant 7).

## Options considered

| Option | Rejected because |
|---|---|
| ImageSharp (managed, memory-safe decoders) | The Split License needs a paid licence once Sprawl passes $1M revenue or if the repository ever stops being source-available. That's a spending decision and a future trap, not an engineering one. Its memory safety is the real advantage; decoding only in the worker, after the scan and the header limits, contains most of what it would buy |
| Magick.NET or NetVips | Much larger native surface (dozens of coders) for three formats |
| Decode in the web tier as the upload arrives | Puts a native decoder in the internet-facing process, on bytes nobody has scanned. The header check covers what the web tier needs to answer the developer |
| Serve originals, or only strip metadata from them | Stripping by parsing leaves whatever the stripper doesn't know about. Re-encoding from pixels leaves nothing but pixels, and fixes sizes for pages |
| Presigned R2 URLs in `<img>` | Adds R2's host to `img-src`, changes the URL on every page view (no caching), and exposes the bucket host to every buyer |
| A public R2 bucket or custom domain for images | A second origin in the CSP, and images of held or delisted titles would stay reachable to anyone with the address |
| Store images in PostgreSQL | Boring, but bloats the database and its backups with binary data the artifact store already handles |
| Accept GIF or SVG | SVG is a script-capable document, not an image. GIF adds a format for no store-page need; WebP and PNG cover it |

## Consequences

- SkiaSharp and its Linux native library (`NoDependencies` build, glibc only) ship in both images, because Infrastructure is shared; only the worker calls it. Dependabot keeps it current, and its releases follow Chrome's.
- The web tier reads published media from R2 on each uncached request. Front Door caching for `/media/*` (honouring the origin's `Cache-Control`) would take that load off the app; it needs a Terraform change to the route and is left for the infra work.
- Images use one Azure egress each way into the worker and back out to R2; buyers' fetches come from the web tier. At 10 small images per title this is negligible next to builds (*Inferred*).
- **Known-CSAM hash matching (#79)** must cover title media before publication once its vendor is chosen. `TitleMediaPipeline.PublishAsync`, after the scan and before re-encoding, is where that check goes.
- Without an artifact store or quarantine configured, uploads are off and pages simply show no images.

## Revisit when

- A memory-safe decoder with a permissive licence becomes practical in .NET, or SkiaSharp falls behind Chrome's codec fixes.
- Animated media or video trailers are wanted.
- Image traffic becomes a measurable share of web-tier load (add Front Door caching first).
