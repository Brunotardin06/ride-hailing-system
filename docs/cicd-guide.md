# CI/CD in the ride-hailing project

How the pipeline on GitHub works, in practice: what runs, the real configuration, and real output from the first runs.

Code blocks are copied from the project files; the caption gives the file and line numbers. Results come from the GitHub Actions runs of 13 December 2026 and from running the same commands locally (some lines are left out).

Repository: `github.com/Brunotardin06/ride-hailing-system` · Pipeline file: `.github/workflows/ci-cd.yml`

## 1. The short version

Every time code is pushed to GitHub, a machine at GitHub checks it automatically. If everything is fine, it also packages the services and publishes them.

- **CI (Continuous Integration):** does the code still build, and do the tests still pass? Checked on every push and every pull request.
- **CD (Continuous Delivery):** if CI is green on `master`, build the 4 service Docker images and publish them to **GitHub Container Registry** (`ghcr.io`). Anyone can then run the newest version without building it.

```mermaid
flowchart TB
  P["git push<br/>or pull request"] --> B
  P --> F
  subgraph CI["CI: in parallel"]
    B["Backend<br/>restore · build · 15 tests"]
    F["Frontend<br/>npm ci · lint · build"]
  end
  B --> D
  F --> D
  subgraph CD["CD: 4 images in parallel"]
    D["Build images<br/>ride · driver · matching · realtime"]
  end
  D -->|"push to master only"| G[("ghcr.io<br/>:latest + :sha-…")]
  G --> U["docker compose<br/>-f docker-compose.images.yml up"]
```

| Event | Backend + frontend checked | Images built | Images published |
| --- | --- | --- | --- |
| Push to `master` | yes | yes | **yes** |
| Pull request to `master` | yes | yes (to catch a broken Dockerfile) | no |
| Push that only changes `docs/` or `*.md` | skipped | skipped | no |
| "Run workflow" button | yes | yes | yes (when run on `master`) |

The first run took **3 min 7 s**. The second took **1 min 6 s**, because the Docker layers were cached (chapter 8).

## 2. Vocabulary, with our names

| Term | Meaning | In this project |
| --- | --- | --- |
| **GitHub Actions** | GitHub's built-in CI/CD service | the only tool used, nothing to install |
| **Workflow** | A YAML file that describes the pipeline | `.github/workflows/ci-cd.yml`, named `CI/CD` |
| **Trigger** (`on:`) | What starts the workflow | push / pull request to `master`, manual button |
| **Job** | A group of steps on one fresh machine; jobs run in parallel unless one `needs` another | `backend`, `frontend`, `docker` (×4) |
| **Step** | One command (`run:`) or one ready-made action (`uses:`) | `dotnet test`, `npm run lint`, … |
| **Runner** | The virtual machine that runs a job, deleted afterwards | `ubuntu-latest`, given by GitHub |
| **Action** | A reusable step published by someone else | `actions/checkout`, `docker/build-push-action`, … |
| **Matrix** | Run the same job several times with different values | one image job per service |
| **Artifact** | A file the run keeps for download | `test-results` (.trx), `frontend-dist` |
| **Registry** | A server that stores Docker images | GitHub Container Registry, `ghcr.io/brunotardin06/…` |
| **`GITHUB_TOKEN`** | A temporary key GitHub gives each run | used to log in to `ghcr.io`, no secret to create |

### Where the files are

| File | What it is |
| --- | --- |
| `.github/workflows/ci-cd.yml` | The whole pipeline (133 lines) |
| `tests/RideHailing.Tests/` | The unit-test project (xUnit, 15 tests) |
| `RideHailing.slnx` | The solution; the test project is added here, so `dotnet test` finds it |
| `src/services/*/Dockerfile` | How each image is built (already used by `docker-compose.yml`) |
| `docker-compose.images.yml` | Runs the published images instead of building them |
| `README.md` | Shows the pipeline status badge at the top |

## 3. When the pipeline starts

**`.github/workflows/ci-cd.yml`** · lines 8–25

```yaml
name: CI/CD

on:
  push:
    branches: [master]
    paths-ignore: ["docs/**", "**.md"]     # a docs-only change does not need a new build
  pull_request:
    branches: [master]
    paths-ignore: ["docs/**", "**.md"]
  workflow_dispatch:          # "Run workflow" button in the Actions tab

# A newer push on the same branch cancels the older, still-running pipeline.
concurrency:
  group: ci-cd-${{ github.ref }}
  cancel-in-progress: true

permissions:
  contents: read
```

- **`push` / `pull_request`:** only for `master`, the branch this project uses.
- **`paths-ignore`:** a change to documentation alone (like this PDF) does not rebuild everything.
- **`workflow_dispatch`:** adds a "Run workflow" button in the **Actions** tab, to run it by hand.
- **`concurrency`:** if you push twice quickly, the older run is cancelled. Only the newest code matters.
- **`permissions: contents: read`:** by default the jobs can only read the repository. The `docker` job asks for more itself (chapter 6).

## 4. CI job 1: the backend

**`.github/workflows/ci-cd.yml`** · lines 29–53

```yaml
backend:
  name: Backend (build + test)
  runs-on: ubuntu-latest
  steps:
    - uses: actions/checkout@v7

    - uses: actions/setup-dotnet@v6
      with:
        dotnet-version: 10.0.x

    - name: Restore
      run: dotnet restore RideHailing.slnx

    - name: Build
      run: dotnet build RideHailing.slnx -c Release --no-restore

    - name: Test
      run: dotnet test RideHailing.slnx -c Release --no-build --logger trx --results-directory TestResults

    - name: Upload test results
      if: always()          # also when tests fail, so you can see which ones
      uses: actions/upload-artifact@v7
      with:
        name: test-results
        path: TestResults/*.trx
```

On a fresh Ubuntu machine, this job:

1. **Checks out** the repository (`actions/checkout`).
2. **Installs .NET 10** (`actions/setup-dotnet`).
3. **Restores** the NuGet packages for the whole solution: the 4 services, the shared library and the tests.
4. **Builds** in Release mode. A compile error anywhere stops the pipeline here.
5. **Runs the tests**, and writes the results as a `.trx` file.
6. **Uploads** the results as the artifact `test-results`. `if: always()` means this also happens when a test fails, so you can see which one.

`--no-restore` and `--no-build` avoid doing the same work twice: each step continues from the previous one.

### The test project

**`tests/RideHailing.Tests/RideHailing.Tests.csproj`** · lines 1–28

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <!-- Unit tests for the domain rules (state machines, duplicate detection, distance). No Docker needed. -->
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <IsPackable>false</IsPackable>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
    <PackageReference Include="xunit" Version="2.9.3" />
    <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
  </ItemGroup>

  <ItemGroup>
    <Using Include="Xunit" />
  </ItemGroup>

  <ItemGroup>
    <ProjectReference Include="..\..\src\shared\RideHailing.Shared\RideHailing.Shared.csproj" />
    <ProjectReference Include="..\..\src\services\RideService\RideService.csproj" />
    <ProjectReference Include="..\..\src\services\DriverService\DriverService.csproj" />
    <ProjectReference Include="..\..\src\services\MatchingService\MatchingService.csproj" />
  </ItemGroup>

</Project>
```

The tests reference the services directly, so they test the **real domain classes**. They need no database, no RabbitMQ and no Kafka, so they run in about 0.1 s.

| Test class | What it protects | Tests |
| --- | --- | --- |
| `RideTests` | The ride state machine: allowed transitions, only the right driver/passenger can act | 6 |
| `DriverTests` | The driver state machine: one offer at a time, a duplicate "completed" counts once | 4 |
| `MessagingTests` | Duplicate detection (`ProcessedMessageCache`), the Kafka location cache, distance | 5 |

### Three examples

A ride that is already in progress may not be cancelled:

**`tests/RideHailing.Tests/RideTests.cs`** · lines 67–74

```csharp
[Fact]
public void Cannot_cancel_a_ride_in_progress()
{
    var ride = AssignedRide();
    ride.Start(DriverId);

    Assert.Throws<ConflictException>(() => ride.Cancel(Passenger, "too late"));
}
```

A duplicate `ride.completed` event (RabbitMQ can deliver twice) must not count the ride twice:

**`tests/RideHailing.Tests/DriverTests.cs`** · lines 34–47

```csharp
[Fact]
public void Finishing_a_ride_frees_the_driver_and_counts_it()
{
    var driver = AvailableDriver();
    var rideId = Guid.NewGuid();
    driver.ReserveFor(rideId);
    driver.ConfirmRide(rideId);

    driver.FinishRide(rideId);
    driver.FinishRide(rideId); // duplicate "ride.completed" event: must not count twice

    Assert.Equal(DriverStatus.Available, driver.Status);
    Assert.Equal(1, driver.CompletedRides);
}
```

The memory check used by Matching and Realtime recognises an event id it has seen:

**`tests/RideHailing.Tests/MessagingTests.cs`** · lines 11–19

```csharp
[Fact]
public void Duplicate_event_id_is_detected()
{
    var cache = new ProcessedMessageCache();
    var eventId = Guid.NewGuid();

    Assert.True(cache.TryMarkProcessed(eventId));
    Assert.False(cache.TryMarkProcessed(eventId));
}
```

Each test follows the same pattern: **arrange** (create the object), **act** (call the method), **assert** (check the result).

### Output

```text
$ dotnet test RideHailing.slnx -c Release
Test run for /w/tests/RideHailing.Tests/bin/Release/net10.0/RideHailing.Tests.dll (.NETCoreApp,Version=v10.0)
A total of 1 test files matched the specified pattern.

Passed!  - Failed:     0, Passed:    15, Skipped:     0, Total:    15, Duration: 70 ms - RideHailing.Tests.dll (net10.0)
```

## 5. CI job 2: the frontend

**`.github/workflows/ci-cd.yml`** · lines 56–84

```yaml
frontend:
  name: Frontend (lint + build)
  runs-on: ubuntu-latest
  defaults:
    run:
      working-directory: frontend
  steps:
    - uses: actions/checkout@v7

    - uses: actions/setup-node@v7
      with:
        node-version: 24
        cache: npm
        cache-dependency-path: frontend/package-lock.json

    - name: Install (exact versions from package-lock.json)
      run: npm ci

    - name: Lint
      run: npm run lint

    - name: Build (type-check + bundle)
      run: npm run build

    - name: Upload build
      uses: actions/upload-artifact@v7
      with:
        name: frontend-dist
        path: frontend/dist
```

- **`defaults.run.working-directory`:** every `run:` command starts in `frontend/`, so it doesn't need a `cd` each time.
- **`cache: npm`:** downloaded packages are kept between runs. The key is `package-lock.json`, so the cache is reused until a dependency changes.
- **`npm ci`** installs **exactly** the versions in `package-lock.json` (not `npm install`, which may update them). The build is then the same on every machine.
- **`npm run lint`** runs **oxlint**. Errors fail the job; warnings are only shown (there are 2, both about React hooks).
- **`npm run build`** runs `tsc -b && vite build`, so a **TypeScript type error fails the pipeline** too.
- The finished site (`dist/`) is uploaded as the artifact `frontend-dist`.

This job runs **at the same time** as the backend job. The whole CI part therefore takes as long as the slowest of the two, about 40 s.

## 6. CD: building and publishing the images

**`.github/workflows/ci-cd.yml`** · lines 87–133

```yaml
docker:
  name: Image ${{ matrix.image }}
  needs: [backend, frontend]       # only runs when both CI jobs are green
  runs-on: ubuntu-latest
  permissions:
    contents: read
    packages: write                # needed to push to ghcr.io
  strategy:
    fail-fast: false
    matrix:
      include:
        - { service: RideService,     image: ride-service }
        - { service: DriverService,   image: driver-service }
        - { service: MatchingService, image: matching-service }
        - { service: RealtimeService, image: realtime-service }
  env:
    # Publish only for a real push to master (not for pull requests).
    PUBLISH: ${{ github.event_name != 'pull_request' && github.ref == 'refs/heads/master' }}
    DOCKER_BUILD_RECORD_UPLOAD: false   # skip the extra .dockerbuild artifact per image
  steps:
    - uses: actions/checkout@v7

    - name: Image name (registry names must be lowercase)
      run: echo "IMAGE=ghcr.io/${GITHUB_REPOSITORY_OWNER,,}/${{ matrix.image }}" >> "$GITHUB_ENV"

    - uses: docker/setup-buildx-action@v4

    - name: Log in to GitHub Container Registry
      if: env.PUBLISH == 'true'
      uses: docker/login-action@v4
      with:
        registry: ghcr.io
        username: ${{ github.actor }}
        password: ${{ secrets.GITHUB_TOKEN }}   # automatic token, no secret to create

    - name: Build (and push on master)
      uses: docker/build-push-action@v7
      with:
        context: .                                      # repo root: services need src/shared
        file: src/services/${{ matrix.service }}/Dockerfile
        push: ${{ env.PUBLISH == 'true' }}
        tags: |
          ${{ env.IMAGE }}:latest
          ${{ env.IMAGE }}:sha-${{ github.sha }}
        labels: org.opencontainers.image.source=${{ github.server_url }}/${{ github.repository }}
        cache-from: type=gha,scope=${{ matrix.image }}
        cache-to: type=gha,mode=max,scope=${{ matrix.image }}
```

### `needs`: CD only after CI

`needs: [backend, frontend]` means this job waits for both CI jobs. **If one of them fails, no image is built and nothing is published.** This is the main safety rule: a broken version never reaches the registry.

### The matrix: one job per service

The `include` list creates **4 jobs** from one description, and they run in parallel. `matrix.service` is the folder name (`RideService`), and `matrix.image` is the image name (`ride-service`). `fail-fast: false` means one broken image does not cancel the other three.

### Publish only from `master`

`PUBLISH` is `true` only for a push to `master`. For a pull request the images are still **built**, which checks the Dockerfiles, but the login and the push are skipped. Code that was not merged is never published.

### Logging in without a secret

`secrets.GITHUB_TOKEN` is created by GitHub for each run and expires when the run ends. `packages: write` gives it permission to push images, and only this job asks for it.

### The tags

Every image gets two tags:

| Tag | Example | Use |
| --- | --- | --- |
| `latest` | `ghcr.io/brunotardin06/ride-service:latest` | "the newest green build of master" |
| `sha-<commit>` | `…/ride-service:sha-476b4424b5215afcd10d152082e6d7766ade8ea3` | an exact version; to go back to an older build, use its tag |

Registry names must be lowercase, but the owner is `Brunotardin06`. The step `${GITHUB_REPOSITORY_OWNER,,}` (bash: "to lowercase") fixes that.

### The cache

`cache-from` / `cache-to: type=gha` store the Docker layers in the GitHub Actions cache, one `scope` per image. The Dockerfiles copy the `.csproj` files and restore **before** copying the code, so the slow `dotnet restore` layer is reused as long as no package changes:

**`src/services/RideService/Dockerfile`** · lines 4–22

```dockerfile
# Build stage: restore and publish using the full .NET SDK image.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Restore first (cached as long as the project files do not change).
COPY src/shared/RideHailing.Shared/RideHailing.Shared.csproj src/shared/RideHailing.Shared/
COPY src/services/RideService/RideService.csproj src/services/RideService/
RUN dotnet restore src/services/RideService/RideService.csproj
COPY src/shared/ src/shared/
COPY src/services/RideService/ src/services/RideService/
RUN dotnet publish src/services/RideService/RideService.csproj -c Release -o /app/publish --no-restore

# Runtime stage: only the ASP.NET Core runtime, much smaller.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:8080
# 8080 = REST (HTTP/1.1), 8081 = gRPC (HTTP/2)
EXPOSE 8080 8081
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "RideService.dll"]
```

The pipeline uses the **same Dockerfiles** as `docker compose up --build` on your laptop. If it builds in the pipeline, it builds locally too.

## 7. The first runs

Both runs were pushes to `master`, and both were green.

| Job | Run 1 (no cache) | Run 2 (cache) |
| --- | --- | --- |
| Frontend (lint + build) | 17 s | 15 s |
| Backend (build + test) | 42 s | 37 s |
| Image ride-service | 139 s | 19 s |
| Image driver-service | 118 s | 24 s |
| Image matching-service | 105 s | 21 s |
| Image realtime-service | 92 s | 22 s |
| **Whole pipeline** | **3 min 7 s** | **1 min 6 s** |

The steps of the backend job in run 1:

```text
Backend (build + test)          success  42s
   Set up job                   success   1s
   Run actions/checkout@v7      success   0s
   Run actions/setup-dotnet@v6  success   8s
   Restore                      success  14s
   Build                        success  12s
   Test                         success   3s
   Upload test results          success   1s
```

Artifacts kept by each run (for 90 days by default): `test-results` (3 KB) and `frontend-dist` (160 KB).

## 8. Why the second run is 3× faster

In run 1, each image job spent 70–120 s in the build step: downloading the .NET images, restoring the packages and compiling. In run 2 nothing in `src/` had changed, so every layer came from the cache and **the build step took about 5 s per image**.

A normal code change sits in between. The restore layer is reused, and only the changed service and the shared library are compiled again.

## 9. When something breaks

To see what a red pipeline shows, a rule was broken on purpose **in a throwaway copy**, not in the repository: `Ride.cs` was changed to allow `InProgress → Cancelled`, so a passenger could cancel a ride that has already started:

```text
[RideStatus.InProgress] = [RideStatus.Completed, RideStatus.Cancelled],   ← the "mistake"

$ dotnet test RideHailing.slnx -c Release
[xUnit.net 00:00:00.28]     RideHailing.Tests.RideTests.Cannot_cancel_a_ride_in_progress [FAIL]
  Failed RideHailing.Tests.RideTests.Cannot_cancel_a_ride_in_progress [4 ms]
  Error Message:
   Assert.Throws() Failure: No exception was thrown
Expected: typeof(RideHailing.Shared.Hosting.ConflictException)
  Stack Trace:
     at RideHailing.Tests.RideTests.Cannot_cancel_a_ride_in_progress() in /w/tests/RideHailing.Tests/RideTests.cs:line 73

Failed!  - Failed:     1, Passed:    14, Skipped:     0, Total:    15, Duration: 90 ms
```

On GitHub this would mean:

1. The **Test** step fails, so the `backend` job turns red ✗.
2. `test-results` is still uploaded (`if: always()`), so you can download it to see the failing test.
3. The 4 `docker` jobs are **skipped** (`needs`). `latest` on `ghcr.io` stays the last good version.
4. On a pull request, the red ✗ is shown on the PR before it is merged.
5. GitHub e-mails the person who pushed.

| What breaks | Where the pipeline stops |
| --- | --- |
| C# compile error | Backend → Build |
| A broken rule (test) | Backend → Test |
| TypeScript type error | Frontend → Build |
| Lint error | Frontend → Lint |
| Broken Dockerfile | Image … → Build (and nothing is published) |

## 10. Using the published images

The images are **public** (the repository is public), so anyone can pull them without logging in:

```text
$ docker pull ghcr.io/brunotardin06/ride-service:latest
Digest: sha256:1956d978fd4df5f30c9e7e575900fc6e43349259605531b298aeff746ea6e150
Status: Downloaded newer image for ghcr.io/brunotardin06/ride-service:latest
```

`docker-compose.images.yml` replaces "build it" with "pull it" for the 4 services. Everything else (ports, environment, PostgreSQL, RabbitMQ, Kafka) comes from the normal `docker-compose.yml`:

**`docker-compose.images.yml`** · lines 1–23

```yaml
# Run the system from the images the CI/CD pipeline published to GitHub Container Registry,
# instead of building them locally. No .NET SDK and no source build needed.
#
#   docker compose -f docker-compose.yml -f docker-compose.images.yml up -d
#
# "latest" = the last green build of master. For an exact version use the tag sha-<commit>.

x-image-defaults: &pull
  pull_policy: always   # always fetch the newest "latest" from ghcr.io

services:
  ride-service:
    image: ghcr.io/brunotardin06/ride-service:latest
    <<: *pull
  driver-service:
    image: ghcr.io/brunotardin06/driver-service:latest
    <<: *pull
  matching-service:
    image: ghcr.io/brunotardin06/matching-service:latest
    <<: *pull
  realtime-service:
    image: ghcr.io/brunotardin06/realtime-service:latest
    <<: *pull
```

### Test: run the system from the registry

```text
$ docker compose -f docker-compose.yml -f docker-compose.images.yml up -d
$ docker ps --format '{{.Names}}  {{.Image}}'
ride-hailing-v2-matching-service-1   ghcr.io/brunotardin06/matching-service:latest
ride-hailing-v2-realtime-service-1   ghcr.io/brunotardin06/realtime-service:latest
ride-hailing-v2-driver-service-1     ghcr.io/brunotardin06/driver-service:latest
ride-hailing-v2-ride-service-1       ghcr.io/brunotardin06/ride-service:latest

$ curl -X POST localhost:5001/api/rides -d '{… "pickup":"Eindhoven Centraal","destination":"Strijp-S"}'
{"id":"b7f6a8f0-…","status":"Requested", …}

matching-service-1  | Received ride.requested 3816f49a-… on matching-service (correlation 745a3918-…)
matching-service-1  | Ride b7f6a8f0-…, attempt 1: 2 available driver(s)
matching-service-1  | Offered ride b7f6a8f0-… to Emma de Vries (attempt 1)
```

The images built by the pipeline work end to end: REST → RabbitMQ → Matching → gRPC → offer.

## 11. Run the same checks on your laptop

The pipeline only runs commands you can also run yourself:

```powershell
# Backend: what the "backend" job does
dotnet restore RideHailing.slnx
dotnet build RideHailing.slnx -c Release --no-restore
dotnet test RideHailing.slnx -c Release --no-build

# Frontend: what the "frontend" job does
cd frontend
npm.cmd ci
npm.cmd run lint
npm.cmd run build

# Validate the workflow file before pushing (optional)
docker run --rm -v "${PWD}/.github/workflows:/w" rhysd/actionlint:latest /w/ci-cd.yml
```

On this laptop, Windows **Smart App Control** blocks DLLs that were just built ("An Application Control policy has blocked this file"), and it also blocks the oxlint binary. That is a Windows setting, not a code problem. The same commands work in a Linux container, which is also what GitHub uses:

```powershell
docker run --rm -v "${PWD}:/w" -w /w mcr.microsoft.com/dotnet/sdk:10.0 dotnet test RideHailing.slnx
```

### See it on GitHub

- **Actions** tab → workflow **CI/CD** → a run → the 6 jobs, with the log of every step.
- **Run workflow** button (top right of the workflow page) → starts it by hand.
- The repository page → **Packages** (right side) → the 4 images and their tags.
- `README.md` → the badge at the top shows green "passing" or red "failing" for `master`.

## 12. Choices and why

| Choice | Why | Alternative |
| --- | --- | --- |
| **GitHub Actions** | The code is already on GitHub; free for public repositories; nothing to host | Jenkins, GitLab CI, Azure DevOps: another server or account |
| **One workflow file** | The project is small; the whole pipeline is visible in 133 lines | Separate `ci.yml` and `cd.yml` (useful when they grow) |
| **Unit tests only** | Fast (0.1 s), no infrastructure needed, cover the rules that matter most | Integration tests with PostgreSQL/RabbitMQ in containers (slower, more set-up) |
| **CD = publish images** | A ready-to-run artifact for every green commit, no cloud account needed | Deploy to Azure/AWS/a VPS: costs money and needs secrets |
| **ghcr.io** | Same account as the code; `GITHUB_TOKEN` is enough | Docker Hub: separate account and access token |
| **Tags `latest` + `sha-…`** | Easy to run "the newest", and every version stays reachable | Version numbers (`v1.2.0`) via Git tags |
| **Same Dockerfiles as compose** | One way to build, so "works in CI" means "works locally" | Separate CI build scripts |

## 13. Limits and next steps

1. **No deployment to a server.** "CD" here means Continuous **Delivery**: the images are ready to run, but nothing starts them automatically. A next step would be a job that deploys to a server or a cloud service after `docker`.
2. **No integration tests.** The pipeline does not check RabbitMQ, Kafka, gRPC or SignalR together. A next step: start `docker compose` in the pipeline and run a few API calls, like the smoke test in chapter 10.
3. **Frontend not packaged.** The frontend is built and kept as an artifact, but there is no frontend image. It still runs with `npm run dev`.
4. **No branch protection.** GitHub still allows merging a pull request with a red pipeline. This can be switched on in the repository settings: *Branches → require status checks to pass*.
5. **`latest` moves.** Someone using `latest` always gets the newest build. For a fixed version, use the `sha-…` tag.
6. **No code coverage or security scan.** Both could be added as extra steps (`coverlet`, `dependabot`, `trivy`).

## 14. Questions you may get

**What is the difference between CI and CD here?**
CI checks every change: build, tests, lint. CD turns every green change on `master` into published Docker images that can be run directly.

**What happens if a test fails?**
The backend job turns red, the image jobs are skipped, and nothing is published. `latest` stays the last good version.

**Why do pull requests build the images but not publish them?**
To find a broken Dockerfile before merging, without publishing code that has not been accepted.

**Where are the secrets?**
There are none. The registry login uses `GITHUB_TOKEN`, which GitHub creates for each run, and only the image job gets write access to packages.

**Why is the second run faster?**
The Docker layers and npm packages are cached. Only what changed is built again.

**What do the tests actually test?**
The domain rules: the ride and driver state machines, duplicate detection for RabbitMQ events, and the Kafka location cache. They need no infrastructure, so they are fast and stable.

**Why not test RabbitMQ and Kafka in the pipeline?**
That needs the containers in the pipeline. It is possible, but slower and more work to set up. It is the first item on the next-steps list.

**How do I run the version that the pipeline built?**
`docker compose -f docker-compose.yml -f docker-compose.images.yml up -d`.

**How do I go back to an older version?**
Change `:latest` to the `:sha-<commit>` tag of a green build in `docker-compose.images.yml`.
