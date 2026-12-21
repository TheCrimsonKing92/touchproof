using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

public sealed class OrchestratorProjectRegistry
{
    public const string RegistryHomeEnvironmentVariable = "MCG_ORCHESTRATOR_PROJECT_REGISTRY";
    private const string RegistryFileName = "projects.json";
    private const string CurrentProjectFileName = "current-project.txt";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public OrchestratorProjectRegistry(string registryDirectory, string? dataRootDirectory = null)
    {
        RegistryDirectory = Path.GetFullPath(registryDirectory);
        DataRootDirectory = dataRootDirectory is null
            ? OrchestratorDataRoot.Resolve().RootDirectory
            : Path.GetFullPath(dataRootDirectory);
    }

    public string RegistryDirectory { get; }
    public string DataRootDirectory { get; }
    public string RegistryPath => Path.Combine(RegistryDirectory, RegistryFileName);
    public string CurrentProjectPath => Path.Combine(RegistryDirectory, CurrentProjectFileName);
    internal string? ConductSourcesPath { get; init; }
    internal string? ConductSourcesHomeRoot { get; init; }

    internal void PublishConductSources()
    {
        if (ConductSourcesPath is not null)
            ConductSourceListPublisher.Publish(this, ConductSourcesPath, ConductSourcesHomeRoot);
    }

    public DefaultProjectStateLocation? GetDefaultStateLocation(string repositoryRoot) =>
        LoadFile().DefaultProjectStateLocations?.SingleOrDefault(location =>
            DefaultProjectStateLocation.SameRoot(location.RepositoryRoot, repositoryRoot));

    public void RecordDefaultStateLocation(DefaultProjectStateLocation location)
    {
        _ = location.ResolveStateDirectory(DataRootDirectory);
        using var write = AcquireWriteLease();
        var file = LoadFile();
        file.DefaultProjectStateLocations ??= [];
        if (file.DefaultProjectStateLocations.Any(existing =>
            DefaultProjectStateLocation.SameRoot(existing.RepositoryRoot, location.RepositoryRoot)))
            throw new InvalidOperationException("Default state location is already recorded for this repository.");
        file.DefaultProjectStateLocations.Add(location with
        {
            RepositoryRoot = DefaultProjectStateLocation.CanonicalRoot(location.RepositoryRoot)
        });
        SaveFile(file);
    }

    public void ClearDefaultStateLocation(string repositoryRoot)
    {
        using var write = AcquireWriteLease();
        var file = LoadFile();
        if (file.DefaultProjectStateLocations is null) return;
        file.DefaultProjectStateLocations.RemoveAll(location =>
            DefaultProjectStateLocation.SameRoot(location.RepositoryRoot, repositoryRoot));
        if (file.DefaultProjectStateLocations.Count == 0) file.DefaultProjectStateLocations = null;
        SaveFile(file);
    }

    public static OrchestratorProjectRegistry CreateDefault(Func<string, string?>? readEnvironment = null)
    {
        var configured = (readEnvironment ?? Environment.GetEnvironmentVariable)(RegistryHomeEnvironmentVariable);
        var dataRoot = OrchestratorDataRoot.Resolve(readEnvironment).RootDirectory;
        var defaultDirectory = OrchestratorDataRoot.ResolveDefaultDirectory();
        var registryDirectory = string.IsNullOrWhiteSpace(configured) ? Path.Combine(defaultDirectory, "projects") : configured;
        var sourcesDirectory = string.IsNullOrWhiteSpace(configured) ? defaultDirectory : registryDirectory;
        return new OrchestratorProjectRegistry(registryDirectory, dataRoot)
        {
            ConductSourcesPath = Path.Combine(sourcesDirectory, ConductSourceListPublisher.FileName)
        };
    }

    public IReadOnlyList<OrchestratorProject> ListProjects()
    {
        var file = LoadFile();
        return file.Projects
            .Select(entry =>
            {
                _ = ResolveStoredBranch(entry);
                var resolution = LearnedIntegrationBranchResolver.Resolve(
                    entry.IntegrationBranch, entry.UseLearnedIntegrationBranch == true,
                    entry.UseLearnedIntegrationBranch == true
                        ? Path.Combine(OrchestratorDataRoot.FromDirectory(DataRootDirectory).ProjectDirectory(entry.Name), "project-model.json")
                        : string.Empty);
                return new OrchestratorProject(entry.Name, Path.GetFullPath(entry.RootDirectory))
                {
                    IntegrationBranch = resolution.Branch,
                    IntegrationBranchSource = resolution.Source,
                    IntegrationBranchNote = resolution.Note,
                    UseLearnedIntegrationBranch = entry.UseLearnedIntegrationBranch == true,
                    DataRootDirectory = DataRootDirectory,
                    Enabled = entry.Enabled == true,
                    IdleStopped = entry.IdleStopped == true,
                    ToolRequirements = ProjectToolRequirement.Validate(entry.ToolRequirements ?? []),
                    Delivery = entry.DeliveryAnswer?.Value ?? ProjectDelivery.Direct,
                    ForgeIdentity = entry.ForgeIdentityAnswer?.Value,
                    ForgeIdentityAnswer = entry.ForgeIdentityAnswer,
                    DeliveryDecider = entry.DeliveryDeciderAnswer?.Value,
                    DeliveryAnswer = entry.DeliveryAnswer,
                    DeliveryDeciderAnswer = entry.DeliveryDeciderAnswer
                };
            })
            .OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public OrchestratorProject CreateProject(string name, string rootDirectory, string? integrationBranch = null)
    {
        using var write = AcquireWriteLease();
        var project = ResolveProjectForCreation(name, rootDirectory, integrationBranch, out var alreadyRegistered);
        if (alreadyRegistered)
        {
            return project;
        }

        var file = LoadFile();
        var entry = new ProjectEntry(project.Name, project.RootDirectory) { IntegrationBranch = integrationBranch };
        file.Projects.Add(entry);
        SaveFile(file);
        return project;
    }

    public OrchestratorProject ResolveProjectForCreation(
        string name,
        string rootDirectory,
        out bool alreadyRegistered) =>
        ResolveProjectForCreation(name, rootDirectory, null, out alreadyRegistered);

    public OrchestratorProject ResolveProjectForCreation(
        string name,
        string rootDirectory,
        string? integrationBranch,
        out bool alreadyRegistered)
    {
        var branch = integrationBranch is null ? TrunkBranchName.Default : TrunkBranchName.Validate(integrationBranch);
        var normalizedName = OrchestratorProjectSelection.NormalizeProjectName(name);
        if (normalizedName.Equals(OrchestratorWorkspace.DefaultProjectName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The default project is implicit and cannot be created.");
        }

        var root = Path.GetFullPath(rootDirectory);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"Project root does not exist: {root}");
        }

        var existing = LoadFile().Projects.FirstOrDefault(project =>
            project.Name.Equals(normalizedName, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            alreadyRegistered = false;
            return new OrchestratorProject(normalizedName, root)
                { IntegrationBranch = branch, DataRootDirectory = DataRootDirectory };
        }

        var existingRoot = Path.GetFullPath(existing.RootDirectory);
        if (!PathsEqual(existingRoot, root))
        {
            throw new InvalidOperationException(
                $"Project '{normalizedName}' is already registered at '{existingRoot}' and cannot be repointed to '{root}'.");
        }

        var existingBranch = ResolveStoredBranch(existing);
        if (integrationBranch is not null && !string.Equals(existingBranch, branch, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Project '{normalizedName}' is already registered with integration branch '{existingBranch}' and cannot be changed to '{branch}'.");
        }

        alreadyRegistered = true;
        return new OrchestratorProject(existing.Name, existingRoot)
        {
            IntegrationBranch = existingBranch, DataRootDirectory = DataRootDirectory,
            Enabled = existing.Enabled == true,
            IdleStopped = existing.IdleStopped == true,
            ToolRequirements = ProjectToolRequirement.Validate(existing.ToolRequirements ?? []),
            Delivery = existing.DeliveryAnswer?.Value ?? ProjectDelivery.Direct,
            ForgeIdentity = existing.ForgeIdentityAnswer?.Value,
            ForgeIdentityAnswer = existing.ForgeIdentityAnswer,
            DeliveryDecider = existing.DeliveryDeciderAnswer?.Value,
            DeliveryAnswer = existing.DeliveryAnswer,
            DeliveryDeciderAnswer = existing.DeliveryDeciderAnswer
        };
    }

    public void SelectProject(string name)
    {
        var normalizedName = OrchestratorProjectSelection.NormalizeProjectName(name);
        Directory.CreateDirectory(RegistryDirectory);
        if (normalizedName.Equals(OrchestratorWorkspace.DefaultProjectName, StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(CurrentProjectPath))
            {
                File.Delete(CurrentProjectPath);
            }

            return;
        }

        _ = GetRequiredProject(normalizedName);
        File.WriteAllText(CurrentProjectPath, normalizedName + Environment.NewLine);
    }

    public void SetFleetEnabled(string name, bool value) =>
        UpdateFleetEntry(name, entry =>
        {
            entry.Enabled = value ? true : null;
            entry.IdleStopped = null;
            return true;
        });

    public bool MarkIdleStopped(string name)
    {
        var marked = false;
        UpdateFleetEntry(name, entry =>
        {
            marked = entry.IdleStopped == true || entry.Enabled == true;
            if (!marked || entry is { IdleStopped: true, Enabled: false }) return false;
            entry.IdleStopped = true;
            entry.Enabled = false;
            return true;
        });
        return marked;
    }

    public void ClearIdleStop(string name) =>
        UpdateFleetEntry(name, entry =>
        {
            if (entry.IdleStopped is null) return false;
            entry.IdleStopped = null;
            return true;
        });

    public void SetToolRequirements(string name, IReadOnlyList<ProjectToolRequirement> requirements)
    {
        var validated = ProjectToolRequirement.Validate(requirements);
        UpdateFleetEntry(name, entry =>
        {
            entry.ToolRequirements = validated.Count == 0 ? null : validated.ToList();
            return true;
        });
    }

    private void UpdateFleetEntry(string name, Func<ProjectEntry, bool> update)
    {
        var normalized = OrchestratorProjectSelection.NormalizeProjectName(name);
        if (normalized.Equals(OrchestratorWorkspace.DefaultProjectName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The default project is implicit and cannot join the project fleet.");
        using var write = AcquireWriteLease();
        var file = LoadFile();
        var entry = file.Projects.FirstOrDefault(project => project.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException(UnknownProjectMessage(normalized));
        if (update(entry)) SaveFile(file);
    }

    public void SetUseLearnedIntegrationBranch(string name, bool value)
    {
        var normalizedName = OrchestratorProjectSelection.NormalizeProjectName(name);
        if (normalizedName.Equals(OrchestratorWorkspace.DefaultProjectName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The default project is implicit and cannot use a learned integration branch.");

        using var write = AcquireWriteLease();
        var file = LoadFile();
        var entry = file.Projects.FirstOrDefault(project =>
            project.Name.Equals(normalizedName, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
            throw new ArgumentException(UnknownProjectMessage(normalizedName));

        entry.UseLearnedIntegrationBranch = value ? true : null;
        SaveFile(file);
    }

    public void SetDeliveryAnswer(string name, OwnerAnswer answer)
    {
        var value = answer.FactKey switch
        {
            ProjectDelivery.ModeKey => ProjectDelivery.ValidateMode(answer.Value),
            ProjectDelivery.DeciderKey => ProjectDelivery.ValidateDecider(answer.Value),
            ProjectForgeIdentity.Key => ProjectForgeIdentity.Validate(answer.Value),
            _ => throw new ArgumentException("Expected delivery, delivery-decider or forge-identity.")
        };
        var normalizedName = OrchestratorProjectSelection.NormalizeProjectName(name);
        if (normalizedName.Equals(OrchestratorWorkspace.DefaultProjectName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("register the project with project create to record delivery");

        using var write = AcquireWriteLease();
        var file = LoadFile();
        var entry = file.Projects.FirstOrDefault(project =>
            project.Name.Equals(normalizedName, StringComparison.OrdinalIgnoreCase));
        if (entry is null) throw new ArgumentException(UnknownProjectMessage(normalizedName));

        var canonical = new OwnerAnswer(answer.FactKey, value, answer.Reason, answer.RecordedUtc);
        if (answer.FactKey == ProjectDelivery.ModeKey) entry.DeliveryAnswer = canonical;
        else if (answer.FactKey == ProjectForgeIdentity.Key) entry.ForgeIdentityAnswer = canonical;
        else entry.DeliveryDeciderAnswer = canonical;
        SaveFile(file);
    }

    public string? ReadSelectedProjectName()
    {
        if (!File.Exists(CurrentProjectPath))
        {
            return null;
        }

        var text = File.ReadAllText(CurrentProjectPath).Trim();
        return string.IsNullOrWhiteSpace(text)
            ? null
            : OrchestratorProjectSelection.NormalizeProjectName(text);
    }

    public OrchestratorProject ResolveActiveProject(string defaultRootDirectory, string? overrideProjectName)
    {
        var selected = overrideProjectName ?? ReadSelectedProjectName();
        if (string.IsNullOrWhiteSpace(selected) ||
            selected.Equals(OrchestratorWorkspace.DefaultProjectName, StringComparison.OrdinalIgnoreCase))
        {
            return new OrchestratorProject(
                OrchestratorWorkspace.DefaultProjectName,
                Path.GetFullPath(defaultRootDirectory));
        }

        return GetRequiredProject(selected);
    }

    public OrchestratorProject GetRequiredProject(string name)
    {
        var normalizedName = OrchestratorProjectSelection.NormalizeProjectName(name);
        if (normalizedName.Equals(OrchestratorWorkspace.DefaultProjectName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The default project is resolved from the current repository root.");
        }

        var match = ListProjects().FirstOrDefault(project =>
            project.Name.Equals(normalizedName, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            throw new ArgumentException(UnknownProjectMessage(normalizedName));
        }

        return match;
    }

    private string UnknownProjectMessage(string normalizedName) =>
        $"Unknown project '{normalizedName}'. Registry: '{RegistryPath}'. " +
        $"Check registry/project selection before creating an entry. Create it with: project create {normalizedName} --root <path>";

    private static string ResolveStoredBranch(ProjectEntry entry)
    {
        try
        {
            return TrunkBranchName.Resolve(entry.IntegrationBranch);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"Project '{entry.Name}' has an invalid integration branch.", ex);
        }
    }

    private RegistryFile LoadFile()
    {
        if (!File.Exists(RegistryPath))
        {
            return new RegistryFile();
        }

        var file = JsonSerializer.Deserialize<RegistryFile>(File.ReadAllText(RegistryPath), JsonOptions)
            ?? new RegistryFile();
        file.Projects.RemoveAll(project => string.IsNullOrWhiteSpace(project.Name) || string.IsNullOrWhiteSpace(project.RootDirectory));
        if (file.DefaultProjectStateLocations is not null)
        {
            foreach (var location in file.DefaultProjectStateLocations)
                _ = location.ResolveStateDirectory(DataRootDirectory);
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            if (file.DefaultProjectStateLocations.Select(location =>
                DefaultProjectStateLocation.CanonicalRoot(location.RepositoryRoot)).Distinct(comparer).Count() !=
                file.DefaultProjectStateLocations.Count)
                throw new InvalidOperationException("Duplicate default state locations for a repository.");
        }
        return file;
    }

    private void SaveFile(RegistryFile file)
    {
        AtomicFile.WriteAllText(RegistryPath, JsonSerializer.Serialize(file, JsonOptions));
        PublishConductSources();
    }

    private RegistryWriteLease AcquireWriteLease()
    {
        var identity = OperatingSystem.IsWindows() ? RegistryPath.ToUpperInvariant() : RegistryPath;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return new RegistryWriteLease("mcg-project-registry-" + key);
    }

    private sealed class RegistryWriteLease : IDisposable
    {
        private readonly Mutex _mutex;

        internal RegistryWriteLease(string name)
        {
            _mutex = new Mutex(false, name);
            try
            {
                if (!_mutex.WaitOne(TimeSpan.FromSeconds(5)))
                    throw new IOException("Timed out waiting to update the project registry.");
            }
            catch (AbandonedMutexException)
            {
                // The previous writer exited. Load the last atomically published registry.
            }
            catch
            {
                _mutex.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            _mutex.ReleaseMutex();
            _mutex.Dispose();
        }
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private sealed class RegistryFile
    {
        public List<ProjectEntry> Projects { get; set; } = [];
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<DefaultProjectStateLocation>? DefaultProjectStateLocations { get; set; }
    }

    private sealed class ProjectEntry
    {
        public ProjectEntry(string name, string rootDirectory)
        {
            Name = name;
            RootDirectory = rootDirectory;
        }

        public string Name { get; set; }
        public string RootDirectory { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Enabled { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? IdleStopped { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ProjectToolRequirement>? ToolRequirements { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? IntegrationBranch { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? UseLearnedIntegrationBranch { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public OwnerAnswer? DeliveryAnswer { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public OwnerAnswer? DeliveryDeciderAnswer { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public OwnerAnswer? ForgeIdentityAnswer { get; set; }
    }
}
