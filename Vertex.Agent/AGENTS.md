# Vertex.Agent

The build agent (assembly `VertexAgent`): a machine-wide service that stays connected to the server and takes jobs
from it: the built-in `test` job and build jobs (see the wiki's `Builds.md`). Artifacts come later. User docs: the wiki's `Build-Agents.md`. See the root AGENTS.md for project-wide rules.

- `AgentApp.cs`: argument parsing, enrollment (`--server` and `--token` check the token with one `Listen`, then save
  `agent.json`), Serilog, and the host (Windows Service, systemd).
- `AgentConfig.cs`: `agent.json` in the agent root (`--root`, `VX_AGENT_ROOT`, default `%ProgramData%\VertexAgent` or
  `/var/lib/vertex-agent`). The token is DPAPI-protected for the machine on Windows, and mode 600 elsewhere.
- `Services/MachineInfo.cs`: what the agent reports about its machine on every `Listen` (OS and CPU type, which become its
  first pools; OS version, CPU model, IP addresses, its folder and disk space). Disk space also goes with each finished
  job. Keep it cheap and never let it fail a connection: anything it can't read is left empty.
- `Services/JobRunner.cs`: a build job. Syncs `<root>/work/<project>/<branch>/<role or job>` with the job's `vxj_`
  token through `Vertex.Workspaces.WorkspaceSync` with `clean` (tracked files match the revision, ignored build outputs
  stay; `workspace: clean` deletes the folder first), then runs each step as a script file in its shell (GitHub's
  conventions per shell), with `VX_*` variables, step `if:` evaluated by `Vertex.Core.Builds.BuildExpression`, step and
  job timeouts, and the whole process tree killed on cancel. Output goes to the job's log on the server, not the agent's
  own; a failed step's last 20 lines also go in the job's message. Never give steps the job token.
- `Services/JobLog.cs`: sends a job's output (`AppendJobLog`) in compressed batches about once a second, one call at a
  time, numbered by line so repeats are harmless. Writing never waits and never fails the build: keep it that way. It's
  flushed before the job is reported finished. `Services/OutputEncoding.cs` decodes output per line (UTF-8, else the
  console's code page).
- `Services/AgentConnection.cs`: the `AgentHub.Listen` loop (contract in `Vertex.Server/Protos/Agents.proto`, client in
  `Vertex.Core/Net/Interfaces/AgentHubInterface.cs`) and the job worker, one job at a time. A build job is reported `running` every 30 s; an answer that it's no longer
  this agent's (cancelled, requeued) cancels the runner.

Rules:

- **Never give up and never crash-loop.** Network and server failures reconnect with back-off (1 s up to 60 s). A token
  the server refuses, or an `AgentStopped` (removed, new token, replaced by another machine), logs the command that fixes
  it and retries every 5 minutes. Exercise these paths when changing the connection.
- **Agent tokens (`vxa_`) reach only `AgentHub`.** The server checks them under their own scheme
  (`Vertex.Server/Agents/AgentAuthenticationHandler.cs`); don't give the agent calls that need a user login.
- **Report job states with retries**: the server requeues a job whose agent disconnects without it, so a lost report
  costs a rerun, not a stuck job. On reconnect the agent sends `current_job_id` so its running job isn't requeued.
- Jobs run on the machine itself, not in containers (see the wiki page for why). Keep it cross-platform.

When the agent gets a Docker image, give it a HEALTHCHECK like the server's and the mirror's: a `VertexAgent health`
command the image runs (the .NET images have no curl), unhealthy when the agent can't reach the server or has stopped
taking jobs. `Vertex.Mirror/MirrorHealth.cs` is the pattern for a process with no port: the service keeps a status file
fresh and the command reads it. Document it in the wiki's agent page.

Test it against the local compose stack: `vx agent add`, then run the printed line with
`dotnet run --project Vertex.Agent -- --server http://127.0.0.1:5000 --token vxa_... --root <scratch folder>`, and
`vx agent test`.

Build: `dotnet build Vertex.Agent/Vertex.Agent.csproj` from the repository root.
