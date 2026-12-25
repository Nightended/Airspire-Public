using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Godot;
using File = System.IO.File;

internal static class UnlockAllCommand
{
    private const string Core = "MegaCrit.Sts2.Core.";
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    internal static void Apply(Assembly game)
    {
        Type Find(string name) => game.GetType(Core + name, throwOnError: true)!;
        var manager = Find("Saves.SaveManager");
        object saves = manager.GetProperty("Instance")!.GetValue(null)!;
        object store = manager.GetField("_saveStore", Instance)!.GetValue(saves)!;
        if (store.GetType() != Find("Saves.GodotFileIo"))
            throw new InvalidDataException("UNLOCK ALL requires the offline save store");

        object profile = manager.GetProperty("CurrentProfileId")!.GetValue(saves)!;
        var progressManager = Find("Saves.Managers.ProgressSaveManager");
        string path = (string)progressManager.GetMethod("GetProgressPathForProfile", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, new[] { profile, null })!;
        string resource = (string)store.GetType().GetMethod("GetFullPath", Instance)!.Invoke(store, new object[] { path })!;
        string root = Path.GetFullPath(ProjectSettings.GlobalizePath("user://default")).TrimEnd(Path.DirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string progressPath = Path.GetFullPath(ProjectSettings.GlobalizePath(resource));
        if (!progressPath.StartsWith(root, StringComparison.Ordinal) || Path.GetFileName(progressPath) != "progress.save")
            throw new InvalidDataException("UNLOCK ALL unexpected local progress path");

        var command = Find("DevConsole.ConsoleCommands.UnlockConsoleCmd");
        var process = command.GetMethod("Process", new[] { Find("Entities.Players.Player"), typeof(string[]) })!;
        object result = process.Invoke(Activator.CreateInstance(command), new object?[] { null, new[] { "all" } })!;
        if (result.GetType().GetField("success")!.GetValue(result) is not true)
            throw new InvalidDataException("UNLOCK ALL command refused the request");

        // The game catches some write failures internally. Compare the file with its own serialized progress.
        object progress = manager.GetProperty("Progress")!.GetValue(saves)!;
        object serial = progress.GetType().GetMethod("ToSerializable")!.Invoke(progress, null)!;
        var migration = manager.GetField("_migrationManager", Instance)!.GetValue(saves)!;
        var getVersion = migration.GetType().GetMethods(Instance).Single(method =>
            method.Name == "GetLatestVersion" && method.IsGenericMethodDefinition && method.GetParameters().Length == 0);
        var schema = getVersion.MakeGenericMethod(serial.GetType()).Invoke(migration, null);
        serial.GetType().GetProperty("SchemaVersion")!.SetValue(serial, schema);
        string expected = (string)Find("Saves.JsonSerializationUtility").GetMethod("ToJson")!
            .MakeGenericMethod(serial.GetType()).Invoke(null, new[] { serial })!;
        if (File.ReadAllText(progressPath) != expected)
            throw new InvalidDataException("UNLOCK ALL progress file did not match the command result");
    }
}
