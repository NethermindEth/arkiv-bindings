// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using NUnit.Framework;

namespace Nethermind.Arkiv.Native.Test;

/// <summary>
/// Where the bindings look for the library with no path configured: beside their assembly, then in the application's
/// base directory, then beside the executable; with none there, the runtime's loader searches.
/// </summary>
public class ArkivNativePathTests
{
    private string _root = null!;

    [SetUp]
    public void CreateRoot() => _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"arkiv-path-{Guid.NewGuid():N}")).FullName;

    [TearDown]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    private string Dir(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    [TestCase("bindings,application,executable", "bindings")]
    [TestCase("application,executable", "application")]
    [TestCase("executable", "executable")]
    [TestCase("", null)]
    public void Takes_the_first_directory_holding_the_library(string holding, string? expected)
    {
        foreach (string name in holding.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            File.WriteAllBytes(Path.Combine(Dir(name), ArkivNative.LibraryFileName), []);
        }

        string? result = ArkivNative.ResolveLibraryPath(
            null,
            Path.Combine(Dir("bindings"), "Nethermind.Arkiv.Bindings.dll"),
            Dir("application"),
            Path.Combine(Dir("executable"), "app"));

        Assert.That(result, Is.EqualTo(expected is null ? null : Path.Combine(_root, expected, ArkivNative.LibraryFileName)));
    }

    [Test]
    public void Searches_on_when_the_assembly_and_executable_locations_are_empty()
    {
        string applicationPath = Path.Combine(Dir("application"), ArkivNative.LibraryFileName);
        File.WriteAllBytes(applicationPath, []);

        Assert.That(ArkivNative.ResolveLibraryPath(null, string.Empty, Dir("application"), null), Is.EqualTo(applicationPath));
    }

    [Test]
    public void Preserves_explicit_library_override()
    {
        File.WriteAllBytes(Path.Combine(Dir("application"), ArkivNative.LibraryFileName), []);
        const string explicitPath = "/custom/libarkiv_ffi.so";

        Assert.That(ArkivNative.ResolveLibraryPath(explicitPath, string.Empty, Dir("application"), null), Is.EqualTo(explicitPath));
    }
}
