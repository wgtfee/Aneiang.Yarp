# Y03: exclude known runtime credential/database assets from Docker context

Base b4c959987a9359766f8d38d94f78cdb2c2184f22.

The existing samples/SampleGateway/Dockerfile uses COPY . . in its build
stage and publishes the project from the repository-relative sample path.
There was no tracked .dockerignore, so known tracked runtime asset **paths**
could be submitted in a local repository-root Docker context even if the
final .NET publish output did not copy them. No real signing key/database
contents were examined, no image was built, and no actual disclosure is claimed.

Keep identical exclusions in the repository-root .dockerignore, sample-root
.dockerignore and samples/SampleGateway/Dockerfile.dockerignore. This protects
the documented repository context and prevents specific-ignore precedence
from reintroducing the paths; the sample-root file also protects accidental
sample-only contexts (the original Dockerfile itself expects repo root).
The exclusions include .git directories/pointers, .jwt-secret, private
temporary files generated for that name, gateway-store.db and typical SQLite
WAL/SHM/rollback-journal sidecars. Both root names and nested paths are matched.
No negative/re-include patterns. Required source/project/configuration inputs
other than these explicitly designated runtime assets remain included.

New .gitignore patterns prevent future accidental additions of these
generated runtime files. Files already tracked and all historical Git objects
remain untouched. They still need an owner-approved rotation/access and source
history remediation decision, independently of this context guard.
No claim that arbitrary secret filenames, content, unrelated Dockerfile
contexts, named contexts, remote Git checkout permissions or old build caches
are protected by this particular list.

Docker's documented Dockerfile-specific ignore precedence and double-star
matching semantics: https://docs.docker.com/build/concepts/context/

Validation: static comparison confirms three identical ignore files, 14
explicit root/recursive exclusion rules, no negations, seven synthetic
runtime names ignored by actual Git check-ignore and four ordinary input
names retained. All three known tracked sensitive path entries remain
in the base tree, sparse-excluded from the checkout. Docker daemon was
stopped and no local Go/Moby matcher toolchain was available. No Docker
daemon was started, no real build context was sent; actual Moby rule evaluation
and full builder context-transfer validation are separate.