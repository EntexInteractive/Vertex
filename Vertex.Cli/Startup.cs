// Copyright 2026 Entex Interactive

using Spectre.Console.Cli;
using Vertex.Cli.Access;
using Vertex.Cli.Agents;
using Vertex.Cli.Auth;
using Vertex.Cli.Branches;
using Vertex.Cli.Builds;
using Vertex.Cli.Config;
using Vertex.Cli.Files;
using Vertex.Cli.Groups;
using Vertex.Cli.Net;
using Vertex.Cli.Projects;
using Vertex.Cli.Users;
using Vertex.Cli.Utils;
using Vertex.Cli.Workspaces;

namespace Vertex.Cli
{
    public static class Startup
    {
        public static void RegisterCommands(IConfigurator config)
        {
            config.AddCommand<ClearCommand>("clear").WithDescription("Clears the console window.");
            config.AddCommand<ClearCommand>("cls").WithDescription("Clears the console window.");

            config.AddCommand<InitCommand>("init").WithDescription("Creates a project on the server and makes this folder its workspace.")
                .WithExample("init")
                .WithExample("init", "--upstream", "UE5/release");
            config.AddCommand<CloneCommand>("clone").WithDescription("Makes a folder a workspace of an existing project and downloads its latest files.")
                .WithExample("clone", "game")
                .WithExample("clone", "game", "D:/Work/Game", "-b", "feature-x");

            config.AddCommand<InfoCommand>("info").WithDescription("Displays server information.");
            config.AddCommand<StatusCommand>("status").WithDescription("Shows files changed since the last submit or sync.");
            config.AddCommand<SubmitCommand>("submit").WithDescription("Submits the changes in the current folder as one revision.")
                .WithExample("submit", "-m", "\"Add jump animation\"")
                .WithExample("submit", "-m", "\"New level\"", "Content/Maps")
                .WithExample("submit", "-m", "\"Fix jump\"", "--merge-to", "main");
            config.AddCommand<MergeCommand>("merge").WithDescription("Merges another branch's changes into this branch (or --into another), on the server.")
                .WithExample("merge", "feature-x")
                .WithExample("merge", "feature-x", "--into", "main", "--take-source")
                .WithExample("merge", "upstream")
                .WithExample("merge", "--into", "upstream");
            config.AddBranch("upstream", branch =>
            {
                branch.SetDescription("Shows or changes the branch of another project this branch takes its files from (a studio engine for a game).");
                branch.SetDefaultCommand<UpstreamCommand>();
                branch.AddCommand<UpstreamSetCommand>("set").WithDescription("Takes this branch's files from another project's branch, or changes how.")
                    .WithExample("upstream", "set", "UE5/release")
                    .WithExample("upstream", "set", "UE5/release", "--read-only");
                branch.AddCommand<UpstreamClearCommand>("clear").WithDescription("Stops taking files from the upstream. The files stay.");
            });

            config.AddCommand<SyncCommand>("sync").WithDescription("Gets the latest (or a given) revision of the branch, keeping local changes.")
                .WithExample("sync")
                .WithExample("sync", "-r", "120");
            config.AddCommand<FetchCommand>("fetch").WithDescription("Shows revisions submitted since your last sync and refreshes file locks, without changing any files. Outside a workspace, links the folder to its project without downloading.")
                .WithExample("fetch")
                .WithExample("fetch", "UE5", "-b", "release");
            config.AddCommand<SwitchCommand>("switch").WithDescription("Switches the workspace to another branch, downloading only the files that differ.")
                .WithExample("switch", "feature-x")
                .WithExample("switch", "feature-x", "--stash")
                .WithExample("switch", "feature-x", "--shelve", "-m", "half-done lighting pass");
            config.AddCommand<LocksCommand>("locks").WithDescription("Lists who has which files locked on this branch.");
            config.AddCommand<UnlockCommand>("unlock").WithDescription("Releases locks held elsewhere: yours from another workspace, or anyone's with manage access.")
                .WithExample("unlock", "Content/Maps/City.umap");
            config.AddCommand<RevertCommand>("revert").WithDescription("Discards local changes to files, restoring them from the server.")
                .WithExample("revert", "Content/Hero.uasset")
                .WithExample("revert", ".");

            config.AddBranch<WorkspaceSettings>("stash", branch =>
            {
                branch.SetDescription("Puts local changes aside on this machine and restores the files, to switch branches or try something else.");
                branch.SetDefaultCommand<StashCommand>();
                branch.AddCommand<StashCommand>("push").WithDescription("Stashes only the changes under the given files or folders.")
                    .WithExample("stash", "push", "Content/Maps", "-m", "lighting test");
                branch.AddCommand<StashListCommand>("list").WithDescription("Lists your stashes, newest first.");
                branch.AddCommand<StashShowCommand>("show").WithDescription("Lists the changes in a stash.");
                branch.AddCommand<StashPopCommand>("pop").WithDescription("Puts a stash's changes back and deletes it. Files changed since stay in the stash.")
                    .WithExample("stash", "pop")
                    .WithExample("stash", "pop", "2", "--force");
                branch.AddCommand<StashApplyCommand>("apply").WithDescription("Puts a stash's changes back and keeps the stash.");
                branch.AddCommand<StashDropCommand>("drop").WithDescription("Deletes a stash.");
            });
            config.AddBranch<WorkspaceSettings>("shelve", branch =>
            {
                branch.SetDescription("Uploads local changes to the server as a shelf others can unshelve, without submitting them. Your files and locks stay.");
                branch.SetDefaultCommand<ShelveCommand>();
                branch.AddCommand<ShelveCommand>("push").WithDescription("Shelves only the changes under the given files or folders.")
                    .WithExample("shelve", "push", "Content/Maps", "-m", "lighting for review");
                branch.AddCommand<ShelveListCommand>("list").WithDescription("Lists your shelves in this project, newest first; --all lists everyone's.");
                branch.AddCommand<ShelveShowCommand>("show").WithDescription("Lists the changes in a shelf.");
                branch.AddCommand<ShelveDeleteCommand>("delete").WithDescription("Deletes a shelf (its owner or a project admin only).");
            });
            config.AddCommand<UnshelveCommand>("unshelve").WithDescription("Puts a shelf's changes in this workspace. Files changed since are left out.")
                .WithExample("unshelve", "12")
                .WithExample("unshelve", "12", "--force");
            config.AddCommand<LoginCommand>("login").WithDescription("Logs in to a server and saves the login for later commands.")
                .WithExample("login")
                .WithExample("login", "https://vertex.example.com", "-u", "alice")
                .WithExample("login", "-u", "ci-bot", "--password-stdin");
            config.AddCommand<ConfigCommand>("config").WithDescription("Shows or changes settings for every command on this machine, such as the default server.")
                .WithExample("config")
                .WithExample("config", "server", "https://vertex.example.com")
                .WithExample("config", "server", "--unset");
            config.AddCommand<LogoutCommand>("logout").WithDescription("Logs out of a server and forgets the saved login.");
            config.AddCommand<PasswdCommand>("passwd").WithDescription("Changes your password.");

            config.AddBranch("user", branch =>
            {
                branch.SetDescription("Manages users (server admins only).");
                branch.AddCommand<AddUserCommand>("add").WithDescription("Adds a user with an initial password.");
                branch.AddCommand<ListUsersCommand>("list").WithDescription("Lists all users.");
                branch.AddCommand<DisableUserCommand>("disable").WithDescription("Stops a user from logging in and ends their logins.");
                branch.AddCommand<EnableUserCommand>("enable").WithDescription("Lets a disabled user log in again.");
                branch.AddCommand<UserAdminCommand>("admin").WithDescription("Makes a user a server admin, or removes it with --remove.");
            });

            config.AddBranch("service", branch =>
            {
                branch.SetDescription("Manages service accounts: logins for programs such as vertex-mirror (server admins only).");
                branch.AddCommand<CreateServiceCommand>("create").WithDescription("Creates a service account and prints its token.")
                    .WithExample("service", "create", "vertex-mirror");
                branch.AddCommand<ListServicesCommand>("list").WithDescription("Lists service accounts and their tokens.");
                branch.AddCommand<ServiceTokenCommand>("token").WithDescription("Makes another token for a service account, e.g. to rotate one.");
                branch.AddCommand<RevokeServiceCommand>("revoke").WithDescription("Revokes a service account's tokens, or one with --token.");
            });

            config.AddBranch("build", branch =>
            {
                branch.SetDescription("Runs and follows builds: the definitions a project manager keeps in .vertex/builds/.");
                branch.AddCommand<RunBuildCommand>("run").WithDescription("Starts a build of the workspace's branch at its latest revision.")
                    .WithExample("build", "run")
                    .WithExample("build", "run", "game", "-o", "config=Shipping")
                    .WithExample("build", "run", "game", "-b", "release", "-r", "1234");
                branch.AddCommand<ListBuildsCommand>("list").WithDescription("Lists the project's latest builds. Same as 'vx builds'.");
                branch.AddCommand<ShowBuildCommand>("show").WithDescription("Shows a build's jobs: where each ran, how it went, and why one failed.")
                    .WithExample("build", "show", "12");
                branch.AddCommand<BuildLogCommand>("log").WithDescription("Prints what a build's job printed, and follows it live while it runs.")
                    .WithExample("build", "log", "12")
                    .WithExample("build", "log", "12", "compile");
                branch.AddCommand<CancelBuildCommand>("cancel").WithDescription("Stops a build. Running jobs stop on their agents within 30 seconds.")
                    .WithExample("build", "cancel", "12");
            });
            config.AddCommand<ListBuildsCommand>("builds").WithDescription("Lists the project's latest builds. Same as 'vx build list'.");

            config.AddBranch("agent", branch =>
            {
                branch.SetDescription("Manages build agents: machines running VertexAgent that take jobs from the server (server admins only).");
                branch.SetDefaultCommand<ListAgentsCommand>();
                branch.AddCommand<AddAgentCommand>("add").WithDescription("Makes a token for a new build agent and prints the line that starts it on its machine.")
                    .WithExample("agent", "add");
                branch.AddCommand<ListAgentsCommand>("list").WithDescription("Lists build agents: connected or not, and what they're doing. Same as 'vx agents'.");
                branch.AddCommand<AgentPoolCommand>("pool").WithDescription("Shows the pools an agent is in, adds it to some, or takes it out with --remove.")
                    .WithExample("agent", "pool", "build-01", "ue5", "gpu")
                    .WithExample("agent", "pool", "build-01", "gpu", "--remove");
                branch.AddCommand<DisableAgentCommand>("disable").WithDescription("Stops an agent from taking new jobs. It stays connected.");
                branch.AddCommand<EnableAgentCommand>("enable").WithDescription("Lets a disabled agent take jobs again.");
                branch.AddCommand<AgentTokenCommand>("token").WithDescription("Gives an agent a new token. The old one stops working at once.");
                branch.AddCommand<RemoveAgentCommand>("remove").WithDescription("Removes an agent. Its job goes back in the queue.");
                branch.AddCommand<TestAgentCommand>("test").WithDescription("Sends a test job and waits for an agent to report it back.")
                    .WithExample("agent", "test")
                    .WithExample("agent", "test", "build-01");
            });
            config.AddCommand<ListAgentsCommand>("agents").WithDescription("Lists build agents. Same as 'vx agent list'.");

            config.AddBranch("group", branch =>
            {
                branch.SetDescription("Manages groups of users. Access granted to a group applies to all its members.");
                branch.AddCommand<CreateGroupCommand>("create").WithDescription("Creates a group.");
                branch.AddCommand<DeleteGroupCommand>("delete").WithDescription("Deletes a group and the access it gave.");
                branch.AddCommand<ListGroupsCommand>("list").WithDescription("Lists groups, or one group's members.");
                branch.AddCommand<AddGroupMembersCommand>("add").WithDescription("Adds users to a group.").WithExample("group", "add", "artists", "alice", "bob");
                branch.AddCommand<RemoveGroupMembersCommand>("remove").WithDescription("Removes users from a group.");
            });

            config.AddBranch<AccessSettings>("access", branch =>
            {
                branch.SetDescription("Shows or changes who can read, write or manage the project.");
                branch.SetDefaultCommand<ListAccessCommand>();
                branch.AddCommand<GrantAccessCommand>("grant").WithDescription("Gives a user or group read, write or admin access.")
                    .WithExample("access", "grant", "artists", "write");
                branch.AddCommand<RevokeAccessCommand>("revoke").WithDescription("Removes a user's or group's access.");
            });

            config.AddCommand<BranchCommand>("branch").WithDescription("Shows, lists, creates (as a copy of the current branch) or deletes branches.")
                .WithExample("branch")
                .WithExample("branch", "list")
                .WithExample("branch", "feature-x")
                .WithExample("branch", "experiment", "--blank")
                .WithExample("branch", "-d", "feature-x")
                .WithExample("branch", "release-1.0", "--merge-to", "release-2.0")
                .WithExample("branch", "--merge-to", "none");
        }
    }
}
