using System;
using System.IO;
using System.Linq;
using System.Text;
using TenantManager.App.Data;
using TenantManager.App.ViewModels;
using Xunit;

namespace TenantManager.Tests;

// SettingsPersistence.SettingsFilePath es estática. Toda clase que la cambie, o que lea o escriba el
// archivo de ajustes (también a través de LocalAiClient, AiQueryService o un ViewModel), debe estar en
// esta colección: sus pruebas no corren a la vez entre sí ni con ninguna otra.
[CollectionDefinition("SettingsFile", DisableParallelization = true)]
public class SettingsFileCollection
{
}

[Collection("SettingsFile")]
public class SettingsPersistenceTests : IDisposable
{
    private readonly string? _previousPath;
    private readonly string _tempDir;
    private readonly string _settingsPath;

    public SettingsPersistenceTests()
    {
        _previousPath = SettingsPersistence.SettingsFilePath;
        _tempDir = Path.Combine(Path.GetTempPath(), "tm-settings-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _settingsPath = Path.Combine(_tempDir, "settings.json");
        SettingsPersistence.SettingsFilePath = _settingsPath;
    }

    public void Dispose()
    {
        SettingsPersistence.SettingsFilePath = _previousPath;
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static AppSettings CustomSettings() => new()
    {
        Theme = "Dark",
        Language = "es",
        IsAiEnabled = true,
        AiEndpoint = "http://ejemplo.invalid/v1/chat/completions",
        AiModelName = "modelo-ficticio",
        IsMcpEnabled = false,
        McpPort = 6001
    };

    private static void AssertSameSettings(AppSettings expected, AppSettings actual)
    {
        Assert.Equal(expected.Theme, actual.Theme);
        Assert.Equal(expected.Language, actual.Language);
        Assert.Equal(expected.IsAiEnabled, actual.IsAiEnabled);
        Assert.Equal(expected.AiEndpoint, actual.AiEndpoint);
        Assert.Equal(expected.AiModelName, actual.AiModelName);
        Assert.Equal(expected.IsMcpEnabled, actual.IsMcpEnabled);
        Assert.Equal(expected.McpPort, actual.McpPort);
    }

    private string[] EntriesInTempDir() =>
        Directory.EnumerateFileSystemEntries(_tempDir, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(_tempDir, p))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

    [Fact]
    public void SaveThenLoad_KeepsAllValues()
    {
        SettingsPersistence.SaveSettings(CustomSettings());

        AssertSameSettings(CustomSettings(), SettingsPersistence.LoadSettings());
    }

    [Fact]
    public void Save_CreatesMissingFolders_AndValuesCanBeLoaded()
    {
        var nestedPath = Path.Combine(_tempDir, "carpeta", "subcarpeta", "settings.json");
        SettingsPersistence.SettingsFilePath = nestedPath;

        SettingsPersistence.SaveSettings(CustomSettings());

        Assert.True(File.Exists(nestedPath));
        AssertSameSettings(CustomSettings(), SettingsPersistence.LoadSettings());
    }

    [Fact]
    public void Load_WithoutFile_ReturnsDefaults_AndCreatesNothing()
    {
        var loaded = SettingsPersistence.LoadSettings();

        AssertSameSettings(new AppSettings(), loaded);
        Assert.Empty(EntriesInTempDir());
    }

    [Theory]
    [InlineData("{ esto no es json")]
    [InlineData("{\"Theme\": \"Dark\", \"Language\":")]
    [InlineData("{\"McpPort\": \"texto\"}")]
    [InlineData("[1, 2, 3]")]
    [InlineData("")]
    [InlineData("   \n")]
    [InlineData("null")]
    public void Load_InvalidFile_ReturnsDefaults_AndLaterSaveAndLoadWork(string content)
    {
        File.WriteAllText(_settingsPath, content);

        var loaded = SettingsPersistence.LoadSettings();

        AssertSameSettings(new AppSettings(), loaded);

        SettingsPersistence.SaveSettings(CustomSettings());
        AssertSameSettings(CustomSettings(), SettingsPersistence.LoadSettings());
        Assert.Equal(new[] { "settings.json" }, EntriesInTempDir());
    }

    [Fact]
    public void Save_WhenPathIsAFolder_DoesNotThrow_AndLoadReturnsDefaults()
    {
        Directory.CreateDirectory(_settingsPath);

        var exception = Record.Exception(() => SettingsPersistence.SaveSettings(CustomSettings()));

        Assert.Null(exception);
        AssertSameSettings(new AppSettings(), SettingsPersistence.LoadSettings());
        Assert.Equal(new[] { "settings.json" }, EntriesInTempDir());
    }

    [Fact]
    public void Save_WhenParentIsAFile_DoesNotThrow()
    {
        var blocker = Path.Combine(_tempDir, "no-es-carpeta");
        File.WriteAllText(blocker, "contenido");
        SettingsPersistence.SettingsFilePath = Path.Combine(blocker, "settings.json");

        var exception = Record.Exception(() => SettingsPersistence.SaveSettings(CustomSettings()));

        Assert.Null(exception);
        Assert.Equal("contenido", File.ReadAllText(blocker));
    }

    [Fact]
    public void LoadAndSave_CreateOnlyTheSettingsFile()
    {
        SettingsPersistence.LoadSettings();
        SettingsPersistence.SaveSettings(CustomSettings());
        SettingsPersistence.LoadSettings();

        Assert.Equal(new[] { "settings.json" }, EntriesInTempDir());
    }

    // Application.Current es null en pruebas: se ejercita el ViewModel sin interfaz.
    [Fact]
    public void SettingsViewModel_CreateAndChangeTheme_SavesAndCreatesOnlyTheSettingsFile()
    {
        var viewModel = new SettingsViewModel();
        Assert.Empty(EntriesInTempDir());

        viewModel.IsDark = true;

        Assert.Equal("Dark", SettingsPersistence.LoadSettings().Theme);
        Assert.Equal(new[] { "settings.json" }, EntriesInTempDir());
    }

    // El registro antiguo usaba una ruta absoluta, que la carpeta temporal no puede observar.
    // Se comprueba que ningún literal compilado de Core ni de App nombre ese archivo.
    [Theory]
    [InlineData(typeof(SettingsPersistence))]
    [InlineData(typeof(SettingsViewModel))]
    public void CompiledAssembly_DoesNotReferenceTheDebugLog(Type typeInAssembly)
    {
        var bytes = File.ReadAllBytes(typeInAssembly.Assembly.Location);
        // Los literales de cadena de .NET se guardan en UTF-16.
        var literal = Encoding.Unicode.GetBytes("settings_debug");

        Assert.Equal(-1, bytes.AsSpan().IndexOf(literal));
        // Control: la búsqueda sí encuentra literales existentes (Core: "settings.json"; App: "Light").
        var known = typeInAssembly == typeof(SettingsPersistence) ? "settings.json" : "Light";
        Assert.True(bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(known)) >= 0);
    }
}
