# JWT signing-key first-initialization concurrency (Y03 related)

Base b4c959987a9359766f8d38d94f78cdb2c2184f22. The original
File.Exists / Generate / WriteAllText sequence could concurrently overwrite
a signing key while another process was already caching and using it.
This change is limited to the dashboard's existing persisted-key path.

- Preserve public constructor/GetSecret signatures, content-root/Data/.jwt-secret
  path, configured-key priority, first-success instance caching, original
  valid JSON secret field and text/BOM handling.
- A successful configured resolution is cached. Otherwise synchronize initial
  resolution on one provider instance. Only an actual missing file can trigger
  generation. Other read, permission, invalid/empty JSON or write failures
  refuse to issue an ephemeral or replacement key. This is an intentional
  fail-closed difference from earlier silent auto-rotation of invalid files:
  repair/restore private key storage or explicitly configure the signing key.
- Write the complete JSON to a unique same-directory file opened exclusively
  with CreateNew; flush payload to disk; use Windows MoveFileExW with flags 0 (no replacement
  or copy fallback), or POSIX link() to atomically create the final name.
  No hard-link support on Unix means fail closed, not copy. .NET 8 Unix
  File.Move(no overwrite) is deliberately not used because its source can
  check existence before rename and can fall back to a non-atomic copy
  ([dotnet/runtime v8.0.16 implementation](https://raw.githubusercontent.com/dotnet/runtime/v8.0.16/src/libraries/System.Private.CoreLib/src/System/IO/FileSystem.Unix.cs)).
  A competing process's complete existing key is read and used, never replaced.
  A publishing winner confirms the persisted value before caching it.
- Unix new-key files use user read/write only; Windows inherits Data directory
  ACLs, without changing any existing ACL or key. The directory and filesystem must
  be controlled by the deployment owner and support the above atomic operation; separate OS identities need shared
  authorized access or explicit provisioned configuration.
- Clean only the current operation's successfully created temp path on failure
  or loss; any cleanup failure refuses startup. No bulk temp scan or automatic
  rotation. A process abruptly terminating before rename may leave its secure
  temp file for operator investigation; payload flush and atomic no-clobber
  publication do not claim portable directory fsync/power-loss durability.
- Never include key material or raw parse errors in logs. Security scope:
  cooperative concurrent processes sharing one trustworthy path, not an
  attacker who already controls the directory or independently configured keys.
  Old unsafe binaries must not simultaneously initialize an absent key during
  a rolling upgrade; provision the key before such a mixed-version startup.

Validation planned: test-only isolated content roots, 18 source regression
cases, real independent-process concurrent barrier with old/new binaries,
same synthetic signing proof and DashboardJwtHelper validation after restart,
configuration and malformed-file negative controls, all generated temporary
key/report files cleaned. No actual credentials were read, rotated or published.

Y03 source asset remediation and key ownership remain separate: known tracked
.jwt-secret/database paths were excluded from checkout. Publish manifest inspection
uses non-credential synthetic placeholders at the same paths and only
ResolvedFileToPublish path metadata, not real file contents.

On Windows, readers allow read and delete sharing (not write sharing) so a fully
published key is readable before the publisher's rename handle closes. UTF BOM
detection is retained; corrupt or unreadable storage is not retried or rotated.
