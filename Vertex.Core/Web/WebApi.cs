// Copyright 2026 Entex Interactive

using System.Reflection;
using Vertex.Core.Data;
using Vertex.Core.Security;
using Vertex.Server;

namespace Vertex.Core.Web
{
    // The web UI's API, answered by two hosts with the same routes and shapes: the desktop app's local API
    // (Vertex.Gui/Controllers) and, for the browser, the server itself (Vertex.Server/Web). Vertex.Web's typed client is
    // generated from the desktop app's, so a change here changes both.

    /// <summary>
    /// The server the web UI talks to and who is logged in there.
    /// </summary>
    /// <param name="Server">The server address: <c>vx config server</c> or the default in the desktop app, the page's own in the browser.</param>
    /// <param name="ServerSource">Where <paramref name="Server"/> came from: <c>vx config</c>, <c>built-in default</c> or <c>this site</c>.</param>
    /// <param name="Username">The logged-in user, or null when not logged in.</param>
    /// <param name="LoggedIn">True when logged in to <paramref name="Server"/>.</param>
    /// <param name="LoginCommand">The CLI command that logs in, for hints.</param>
    public sealed record SessionDto(string Server, string ServerSource, string? Username, bool LoggedIn, string LoginCommand);

    /// <param name="Server">The desktop app's server to log in to, which becomes the default like <c>vx config server</c> (null keeps it). The browser ignores it.</param>
    public sealed record LoginRequestDto(string? Server, string Username, string Password);

    public sealed record ProjectDto(Guid Id, string Name);

    /// <param name="ParentId">The branch this one was created from, or null for the project's first branch.</param>
    /// <param name="MergeTo">The branch this one merges into by default, or null.</param>
    public sealed record BranchDto(Guid Id, string Name, Guid? ParentId, Guid? MergeTo);

    /// <param name="BaseRevision">The parent's revision the branch was made at, 0 without a parent.</param>
    /// <param name="CreatedAt">When it was made, in Unix milliseconds.</param>
    /// <param name="Head">Its latest revision.</param>
    public sealed record BranchNodeDto(Guid Id, string Name, Guid? ParentId, long BaseRevision, Guid? MergeTo, long CreatedAt, long Head);

    /// <param name="LastMergedRevision">The source revision last merged into the target, or null before any merge.</param>
    /// <param name="Pending">The source's revisions the target hasn't taken yet.</param>
    /// <param name="State">What merging the source into the target would do now.</param>
    public sealed record BranchFlowDto(Guid SourceId, Guid TargetId, long? LastMergedRevision, int Pending, VMergeState State);

    /// <param name="SourceProjectId">The source's project: another one for a merge with an upstream.</param>
    /// <param name="TargetRevision">The revision the merge wrote on the target, or null when it had everything.</param>
    public sealed record MergeRecordDto(Guid SourceBranchId, Guid SourceProjectId, string SourceBranch, Guid TargetBranchId, long SourceRevision, long? TargetRevision,
        string Username, long CreatedAt);

    /// <param name="BranchId">The downstream branch, in this project.</param>
    /// <param name="Paths">The folders and files the upstream owns, or null for its top-level ones.</param>
    /// <param name="TakenRevision">The upstream revision the branch took in last, or null before the first merge.</param>
    /// <param name="Behind">Upstream revisions it hasn't taken in.</param>
    /// <param name="PullState">What taking the upstream's new revisions in would do now.</param>
    /// <param name="PushState">What sending the branch's changes up to the upstream would do now.</param>
    public sealed record UpstreamLinkDto(Guid BranchId, Guid UpstreamProjectId, string UpstreamProject, Guid UpstreamBranchId, string UpstreamBranch, string[]? Paths,
        bool ReadOnly, long? TakenRevision, long UpstreamHead, int Behind, VMergeState PullState, VMergeState PushState);

    /// <summary>How a project's branches relate, for the Branches section's graph.</summary>
    public sealed record BranchGraphDto(IReadOnlyList<BranchNodeDto> Branches, IReadOnlyList<BranchFlowDto> Flows, IReadOnlyList<MergeRecordDto> Merges,
        IReadOnlyList<UpstreamLinkDto> Upstreams)
    {
        /// <summary>The web UI's shape of the server's graph.</summary>
        public static BranchGraphDto From(VBranchGraph graph)
        {
            return new BranchGraphDto(
                graph.Branches.Select(b => new BranchNodeDto(b.Id, b.Name, b.ParentId, b.BaseRevision, b.MergeTo, b.CreatedAt, b.Head)).ToList(),
                graph.Flows.Select(f => new BranchFlowDto(f.SourceId, f.TargetId, f.LastMergedRevision, f.Pending, f.State)).ToList(),
                graph.Merges.Select(m => new MergeRecordDto(m.SourceBranchId, m.SourceProjectId, m.SourceBranch, m.TargetBranchId, m.SourceRevision, m.TargetRevision,
                    m.Username, m.CreatedAt)).ToList(),
                graph.Upstreams.Select(u => new UpstreamLinkDto(u.BranchId, u.UpstreamProjectId, u.UpstreamProject, u.UpstreamBranchId, u.UpstreamBranch, u.Paths,
                    u.ReadOnly, u.TakenRevision, u.UpstreamHead, u.Behind, u.PullState, u.PushState)).ToList());
        }
    }

    /// <param name="Number">The revision number, shown as <c>#1234</c>.</param>
    /// <param name="CreatedAt">When it was submitted, in Unix milliseconds.</param>
    /// <param name="Files">How many files it changed.</param>
    public sealed record RevisionDto(long Number, string Message, string Username, string? DisplayName, long CreatedAt, int Files);

    /// <param name="Deleted">True when the revision deleted the file.</param>
    public sealed record RevisionFileDto(string Path, bool Deleted);

    /// <summary>What the logged-in user may manage, for showing the Users section only to those who can use it.</summary>
    /// <param name="ServerAdmin">True for a server admin, who manages users (<c>vx user</c>).</param>
    /// <param name="Level">Their level in the project asked about (<c>Manage</c> or <c>Admin</c> can change its access), or <c>None</c> without one.</param>
    public sealed record PermissionsDto(bool ServerAdmin, AccessLevel Level);

    /// <param name="CreatedAt">When the user was added, in Unix milliseconds.</param>
    /// <param name="LastLoginAt">Their last login, in Unix milliseconds, or null if they never logged in.</param>
    /// <param name="IsService">A service account (<c>vx service</c>), used by a program rather than a person.</param>
    public sealed record UserDto(string Username, string DisplayName, string Email, bool IsAdmin, bool Disabled, bool IsService, long CreatedAt, long? LastLoginAt)
    {
        public static UserDto From(VUser user)
        {
            return new UserDto(user.Username, user.DisplayName, user.Email, user.IsAdmin, user.Disabled, user.IsService, (long)user.CreatedAt.TotalMilliseconds,
                user.LastLoginAt is { } last ? (long)last.TotalMilliseconds : null);
        }
    }

    /// <summary>A new user, like <c>vx user add</c>.</summary>
    /// <param name="DisplayName">The name shown to other people, or null for the username.</param>
    public sealed record CreateUserDto(string Username, string Password, string? DisplayName, string? Email, bool IsAdmin);

    /// <summary>A change to a user, like <c>vx user disable</c>/<c>enable</c>/<c>admin</c>. Null leaves a flag as it is.</summary>
    public sealed record UpdateUserDto(bool? Disabled, bool? IsAdmin);

    /// <param name="Members">How many users are in it.</param>
    /// <param name="CreatedAt">When it was made, in Unix milliseconds.</param>
    public sealed record GroupDto(string Name, int Members, long CreatedAt)
    {
        public static GroupDto From(VGroup group)
        {
            return new GroupDto(group.Name, group.MemberCount, (long)group.CreatedAt.TotalMilliseconds);
        }
    }

    /// <summary>A new group, like <c>vx group create</c>.</summary>
    public sealed record CreateGroupDto(string Name);

    /// <summary>One user's or group's level in a project, like a line of <c>vx access</c>, with who they are.</summary>
    /// <param name="GrantedAt">When the grant was given or last changed, in Unix milliseconds, or null for older grants.</param>
    /// <param name="GrantedBy">Who gave or last changed it, or null when not recorded.</param>
    /// <param name="DisplayName">A user's display name, or null for a group.</param>
    /// <param name="LastLoginAt">A user's last login (a service's latest token use), or for a group its members' latest, in Unix milliseconds.</param>
    /// <param name="Members">A group's member count.</param>
    public sealed record AccessGrantDto(string Name, PrincipalKind Kind, AccessLevel Level, long? GrantedAt, string? GrantedBy, string? DisplayName, bool IsAdmin,
        bool IsService, bool Disabled, long? LastLoginAt, int Members)
    {
        public static AccessGrantDto From(VAccessGrant grant)
        {
            return new AccessGrantDto(grant.Name, grant.Kind, grant.Level, grant.GrantedAt, grant.GrantedBy, grant.DisplayName, grant.IsAdmin, grant.IsService,
                grant.Disabled, grant.LastLoginAt, grant.Members);
        }
    }

    /// <summary>Gives a user or group a level, like <c>vx access grant</c>.</summary>
    /// <param name="Level">Read, Write or Manage.</param>
    public sealed record GrantAccessDto(string Name, AccessLevel Level);

    /// <summary>A new branch, like <c>vx branch</c>.</summary>
    /// <param name="ParentId">The branch to copy, or null to start empty.</param>
    /// <param name="MergeToId">The branch every revision on it is merged into automatically, or null.</param>
    public sealed record CreateBranchDto(string Name, Guid? ParentId, Guid? MergeToId);

    /// <summary>What to do with files changed on both branches: refuse (None), keep the target's, or take the source's.</summary>
    public enum MergeChoice
    {
        None,
        KeepTarget,
        TakeSource
    }

    /// <summary>A merge to run, like <c>vx merge &lt;source&gt; --into &lt;target&gt;</c>.</summary>
    /// <param name="SourceProjectId">The source's project when it's an upstream in another project, else null.</param>
    /// <param name="Message">The revision's description; empty for "Merge source into target".</param>
    public sealed record MergeBranchesDto(Guid SourceBranchId, Guid TargetBranchId, Guid? SourceProjectId, string? Message, MergeChoice Resolve);

    /// <summary>One hop of the merge chain a merge set off.</summary>
    /// <param name="Revision">The revision written on the target, or null when it wrote none.</param>
    /// <param name="Error">Why the chain stopped here, when it did for another reason than conflicts.</param>
    public sealed record AutoMergeDto(string Source, string Target, long? Revision, int Files, int Conflicts, string? Error);

    /// <param name="Revision">The revision written on the target; null when nothing was (up to date, or refused by conflicts).</param>
    /// <param name="Conflicts">The conflicting paths when conflicts refused the merge (at most the first 1,000).</param>
    /// <param name="ConflictsTotal">All conflicts, which may be more than listed.</param>
    /// <param name="Resolved">Conflicts settled by the chosen resolution.</param>
    public sealed record MergeResultDto(long? Revision, int Files, int Resolved, IReadOnlyList<string> Conflicts, int ConflictsTotal, IReadOnlyList<AutoMergeDto> AutoMerges)
    {
        public static MergeResultDto From(MergeResponse response)
        {
            return new MergeResultDto(response.Revision > 0 ? response.Revision : null, response.Files, response.Resolved,
                response.Conflicts.Select(c => c.Path).ToList(), Math.Max(response.ConflictsTotal, response.Conflicts.Count),
                response.AutoMerges.Select(m => new AutoMergeDto(m.SourceBranch, m.TargetBranch, m.Revision > 0 ? m.Revision : null, m.Files,
                    Math.Max(m.ConflictsTotal, m.Conflicts.Count), m.Error.Length > 0 ? m.Error : null)).ToList());
        }

        public static MergeResolution ToResolution(MergeChoice choice)
        {
            return choice switch
            {
                MergeChoice.KeepTarget => MergeResolution.KeepTarget,
                MergeChoice.TakeSource => MergeResolution.TakeSource,
                _ => MergeResolution.None
            };
        }
    }

    /// <param name="MergeToId">The branch to merge into automatically after every revision, or null to stop.</param>
    public sealed record SetMergeToDto(Guid? MergeToId);

    /// <summary>A branch's upstream, like <c>vx upstream set &lt;project&gt;/&lt;branch&gt;</c>.</summary>
    /// <param name="Project">The upstream's project, by name.</param>
    /// <param name="Branch">The upstream branch, by name.</param>
    /// <param name="Paths">The folders and files the upstream owns; empty for its top-level ones, null to keep the link's.</param>
    /// <param name="ReadOnly">Refuse submits to those paths on the branch.</param>
    public sealed record SetUpstreamDto(string Project, string Branch, string[]? Paths, bool ReadOnly);

    /// <param name="Id">The token's id, used to revoke it.</param>
    /// <param name="Name">What it's for, e.g. <c>github mirror</c>.</param>
    public sealed record ServiceTokenDto(Guid Id, string Name, long CreatedAt, long LastUsedAt);

    /// <summary>A service account (<c>vx service</c>) and its tokens, never their secrets.</summary>
    /// <param name="LastUsedAt">Its tokens' latest use, in Unix milliseconds, or null without tokens.</param>
    public sealed record ServiceDto(string Username, string DisplayName, bool Disabled, long CreatedAt, long? LastUsedAt, IReadOnlyList<ServiceTokenDto> Tokens)
    {
        public static ServiceDto From(VServiceAccount account)
        {
            List<ServiceTokenDto> tokens = account.Tokens
                .Select(t => new ServiceTokenDto(t.Id, t.Name, (long)t.CreatedAt.TotalMilliseconds, (long)t.LastUsedAt.TotalMilliseconds))
                .OrderByDescending(t => t.LastUsedAt)
                .ToList();
            return new ServiceDto(account.User.Username, account.User.DisplayName, account.User.Disabled, (long)account.User.CreatedAt.TotalMilliseconds,
                tokens.Count > 0 ? tokens[0].LastUsedAt : null, tokens);
        }
    }

    /// <summary>A new service account and its first token, like <c>vx service create</c>.</summary>
    /// <param name="TokenLabel">What the first token is for, or null for <c>default</c>.</param>
    public sealed record CreateServiceDto(string Name, string? DisplayName, string? TokenLabel);

    /// <summary>Another token for a service account, like <c>vx service token</c>.</summary>
    public sealed record CreateServiceTokenDto(string? Label);

    /// <summary>A new token's secret, shown only this once.</summary>
    public sealed record NewServiceTokenDto(string Token, Guid TokenId, string Service);

    /// <summary>Changes to a build agent. Null leaves a value as it is; <paramref name="Pools"/> replaces its pools.</summary>
    public sealed record UpdateAgentDto(bool? Enabled, IReadOnlyList<string>? Pools);

    /// <summary>An agent's new token, shown only this once. The page builds the <c>VertexAgent --server … --token …</c> line from it.</summary>
    public sealed record AgentTokenDto(string Token, VAgent Agent);

    /// <summary>A test job, like <c>vx agent test</c>.</summary>
    /// <param name="BranchId">The branch it's for, or null for the project's default branch.</param>
    /// <param name="Agent">Send it to this agent only, or null for any agent.</param>
    public sealed record TestJobDto(Guid ProjectId, Guid? BranchId, string? Agent);

    /// <summary>The versions shown in the status bar.</summary>
    /// <param name="Client">The desktop app's version, or in the browser the web UI's (the server's own).</param>
    /// <param name="Server">The server's version, or null when it can't be reached.</param>
    public sealed record VersionDto(string? Client, string? Server)
    {
        /// <summary>An assembly's version as people read it: the informational version without its build metadata.</summary>
        public static string? Of(Assembly assembly)
        {
            string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                int plus = informational.IndexOf('+');
                return plus > 0 ? informational[..plus] : informational;
            }

            return assembly.GetName().Version?.ToString();
        }
    }
}
