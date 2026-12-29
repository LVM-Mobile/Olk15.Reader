# Changelog

## Unreleased

- In 1.2.0-preview.6, keep cached image attachments with exact Content-ID references inside the HTML body’s existing multipart/related group.

- In 1.2.0-preview.5, recover CR-only native messages whose quoted-printable inline text changes during CRLF conversion. The reader re-encodes affected parts as Base64 and verifies the decoded content again.

- In 1.2.0-preview.4, macOS capture keeps the one-minute limit on the live catalog and allows two additional minutes to validate the private copy.

- Added guarded first reads after a macOS volume remount for pending native and cached mail in Olk15.Profile.

- Consolidated classic Outlook attachment discovery, guarded macOS reads, catalog fingerprints, native and cached recovery, and inventory in Olk15.Profile.
- Added matching preview packages for the reader and profile libraries. Nested-message trials remain diagnostic only.

- Added the experimental Olk15.Profile project and local inventory CLI.
- Added protected macOS catalog capture and offline reconstruction for simple MIME messages with detached attachments.

## 1.1.0

- Added cancellable `Olk15Item.ReadAsync` and detailed attachment replacement results.
- Fixed successful replacements on parts removed from the message.
- Reduced memory use during MIME recovery.
- Added XML documentation, Source Link and cross-platform CI.
- Replaced the Python fixture generator with C#.

## 1.0.1

- Updated the minimum System.Security.Cryptography.Pkcs version to 10.0.13.
