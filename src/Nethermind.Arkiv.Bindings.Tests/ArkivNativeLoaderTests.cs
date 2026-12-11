// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using NUnit.Framework;

namespace Nethermind.Arkiv.Native.Test;

/// <summary>
/// The bindings refuse, before they open a store, a native library whose ABI is not the one they were written for — one
/// that predates versioning (no <c>arkiv_abi_version</c>) or reports another version — and say which they found. They
/// refuse a configured library path with no file there too, and report a configured library that cannot be loaded with
/// the loader's reason. Each case that configures the loader runs in a load context of its own, so that this process's
/// stays unconfigured.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivNativeLoaderTests
{
    /// <summary>The package's library for this platform, where a build that is not RID-specific puts it.</summary>
    private static string PackagedLibrary => Path.Combine(AppContext.BaseDirectory, "runtimes", Rid, "native", ArkivNative.LibraryFileName);

    private static string Rid =>
        $"{(OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsWindows() ? "win" : "linux")}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";

    /// <summary>
    /// A library without the export, standing in for one built before versioning: the runtime's own
    /// <c>libSystem.Native</c> unless <c>ARKIV_LEGACY_LIBRARY</c> names another (such as a shim built from an earlier
    /// source).
    /// </summary>
    private static string LegacyLibrary => Environment.GetEnvironmentVariable("ARKIV_LEGACY_LIBRARY")
        ?? Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), OperatingSystem.IsMacOS() ? "libSystem.Native.dylib" : "libSystem.Native.so");

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint AbiVersionCall();

    [Test]
    public void The_packaged_library_reports_the_version_the_bindings_need()
    {
        Assert.That(PackagedLibrary, Does.Exist, "the library built for this platform");
        IntPtr library = NativeLibrary.Load(PackagedLibrary);
        try
        {
            AbiVersionCall version = Marshal.GetDelegateForFunctionPointer<AbiVersionCall>(NativeLibrary.GetExport(library, "arkiv_abi_version"));
            Assert.That(version(), Is.EqualTo(ArkivNative.AbiVersion));
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    [TestCase(1u, "is of ABI version 1")]
    [TestCase(2u, "is of ABI version 2")]
    [TestCase(4u, "is of ABI version 4")]
    [TestCase(0u, "is of ABI version 0")]
    [TestCase(null, "has no arkiv_abi_version export (it predates versioning)")]
    public void Refuses_a_library_of_another_version(uint? actual, string found)
    {
        BadImageFormatException e = Assert.Throws<BadImageFormatException>(() => ArkivNative.EnsureAbi(actual, "/x/libarkiv_ffi.so"))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(e.Message, Does.Contain($"'/x/libarkiv_ffi.so' {found}"));
            Assert.That(e.Message, Does.Contain($"need ABI version {ArkivNative.AbiVersion}"));
            Assert.That(e.FileName, Is.EqualTo("/x/libarkiv_ffi.so"));
        }
    }

    [Test]
    public void Accepts_the_library_of_its_version() => Assert.DoesNotThrow(() => ArkivNative.EnsureAbi(ArkivNative.AbiVersion, "/x/libarkiv_ffi.so"));

    /// <summary>
    /// A configured path with no file there is refused when the bindings are configured, before any store opens, and the
    /// path is not kept: the runtime's own search would otherwise load another library of that name. A later
    /// configuration naming a file is then the one that counts.
    /// </summary>
    [Test]
    public void Refuses_a_configured_library_path_with_no_file()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"arkiv-loader-{Guid.NewGuid():N}", ArkivNative.LibraryFileName);
        AssemblyLoadContext context = NewContext();
        try
        {
            Type native = Bindings(context, typeof(ArkivNative).Assembly.Location);
            MethodInfo configure = native.GetMethod(nameof(ArkivNative.Configure))!;

            TargetInvocationException e = Assert.Throws<TargetInvocationException>(() => configure.Invoke(null, [missing]))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(e.InnerException, Is.TypeOf<FileNotFoundException>());
                Assert.That(((FileNotFoundException)e.InnerException!).FileName, Is.EqualTo(missing));
                Assert.That(LibraryPath(native), Is.Null, "the path is not kept");
            }

            configure.Invoke(null, [PackagedLibrary]);
            Assert.That(LibraryPath(native), Is.EqualTo(PackagedLibrary), "the first configuration that succeeds counts");
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// A configured library the loader cannot load fails with its path and the loader's reason before a store opens, and
    /// neither the runtime's own search nor the package's library is tried in its place, though both would find a
    /// compatible copy: a file that is no library, and one gone after the bindings were configured. The reason is there
    /// also for the first failed load in the process, from which the runtime leaves it out.
    /// </summary>
    [TestCase(false, "file too short")]
    [TestCase(true, "No such file or directory")]
    public void Fails_with_the_loader_cause_when_the_configured_library_cannot_load(bool gone, string cause)
    {
        string root = NewDirectory();
        string library = Path.Combine(root, ArkivNative.LibraryFileName);
        File.WriteAllBytes(library, []);
        AssemblyLoadContext context = NewContext();
        try
        {
            Type native = Bindings(context, typeof(ArkivNative).Assembly.Location);
            native.GetMethod(nameof(ArkivNative.Configure))!.Invoke(null, [library]);
            if (gone) File.Delete(library);
            string store = Path.Combine(root, "store");

            TargetInvocationException e = Assert.Throws<TargetInvocationException>(() => native.GetMethod(nameof(ArkivNative.Open))!.Invoke(null, [ArkivNativeTests.Genesis, store]))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(e.InnerException, Is.InstanceOf<DllNotFoundException>().Or.InstanceOf<BadImageFormatException>());
                Assert.That(e.InnerException!.Message, Does.Contain($"could not be loaded from '{library}'"));
                // The loader's words are glibc's dlerror on Linux; macOS's loader words them its own way.
                if (OperatingSystem.IsLinux()) Assert.That(e.InnerException!.Message, Does.Contain(cause));
                Assert.That(Directory.Exists(store), Is.False, "no store was opened");
            }
        }
        finally
        {
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A configured path relative to the working directory, here a bare file name, names the file found there when the
    /// bindings are configured, and is kept as that file's absolute path: the library loaded later is that file, though
    /// the working directory has changed since and the loader would look for a bare name elsewhere.
    /// </summary>
    [Test]
    public void Keeps_a_relative_configured_library_path_as_the_file_it_named()
    {
        const string Name = "libarkiv-relative";
        string root = NewDirectory();
        File.CreateSymbolicLink(Path.Combine(root, Name), PackagedLibrary);
        string workingDirectory = Environment.CurrentDirectory;
        AssemblyLoadContext context = NewContext();
        try
        {
            Type native = Bindings(context, typeof(ArkivNative).Assembly.Location);
            Environment.CurrentDirectory = root;
            string named = Path.Combine(Environment.CurrentDirectory, Name);
            native.GetMethod(nameof(ArkivNative.Configure))!.Invoke(null, [Name]);
            Environment.CurrentDirectory = workingDirectory;

            Assert.That(LibraryPath(native), Is.EqualTo(named));
            byte[] opened = (byte[])native.GetMethod(nameof(ArkivNative.Open))!.Invoke(null, [ArkivNativeTests.Genesis, null])!;
            native.GetMethod(nameof(ArkivNative.Close))!.Invoke(null, [BitConverter.ToUInt64(opened)]);
        }
        finally
        {
            Environment.CurrentDirectory = workingDirectory;
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A library without the export, loaded as the bindings load one: their assembly in a load context of its own (the
    /// library binds once per assembly instance), pointed at the library, then asked to open a chain.
    /// </summary>
    [Test]
    public void Refuses_a_library_without_the_version_export_before_opening_a_store()
    {
        string library = LegacyLibrary;
        if (!File.Exists(library)) Assert.Ignore($"no library at {library}");
        AssertRefusedBeforeOpening(library, $"'{Path.GetFullPath(library)}' has no arkiv_abi_version export");
    }

    /// <summary>
    /// A library of the previous ABI, whose builds cannot report the accounts their block wrote, is refused with the
    /// version it reports before a store opens. <c>ARKIV_PREVIOUS_LIBRARY</c> names one, such as a shim built from the
    /// source before the version went up; without it there is none to load and the test is skipped.
    /// </summary>
    [Test]
    public void Refuses_a_library_of_the_previous_version_before_opening_a_store()
    {
        string? library = Environment.GetEnvironmentVariable("ARKIV_PREVIOUS_LIBRARY");
        if (library is null || !File.Exists(library)) Assert.Ignore("ARKIV_PREVIOUS_LIBRARY names no library of the previous ABI");
        AssertRefusedBeforeOpening(library,
            $"'{Path.GetFullPath(library)}' is of ABI version {ArkivNative.AbiVersion - 1}, but these bindings need ABI version {ArkivNative.AbiVersion}");
    }

    /// <summary>
    /// The same check when no path is configured and there is no library beside the bindings' assembly, so the loader
    /// takes the one in the application's base directory: a library there without the export is refused before a store
    /// opens too.
    /// </summary>
    [Test]
    public void Refuses_a_library_beside_the_application_without_the_version_export()
    {
        string library = LegacyLibrary;
        if (!File.Exists(library)) Assert.Ignore($"no library at {library}");

        // Read while the base directory is still the test's own: the genesis path is relative to it.
        string genesis = ArkivNativeTests.Genesis;
        const string BaseDirectoryKey = "APP_CONTEXT_BASE_DIRECTORY";
        object? baseDirectory = AppContext.GetData(BaseDirectoryKey);
        string root = NewDirectory();
        string assemblyDirectory = Directory.CreateDirectory(Path.Combine(root, "bindings")).FullName;
        string applicationDirectory = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        string assembly = Path.Combine(assemblyDirectory, Path.GetFileName(typeof(ArkivNative).Assembly.Location));
        File.Copy(typeof(ArkivNative).Assembly.Location, assembly);
        string fallback = Path.Combine(applicationDirectory, ArkivNative.LibraryFileName);
        File.CreateSymbolicLink(fallback, library);
        AssemblyLoadContext context = NewContext();
        try
        {
            AppContext.SetData(BaseDirectoryKey, applicationDirectory + Path.DirectorySeparatorChar);
            Type native = Bindings(context, assembly);
            native.GetMethod(nameof(ArkivNative.Configure))!.Invoke(null, [null]);
            string store = Path.Combine(root, "store");

            TargetInvocationException e = Assert.Throws<TargetInvocationException>(() => native.GetMethod(nameof(ArkivNative.Open))!.Invoke(null, [genesis, store]))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(LibraryPath(native), Is.EqualTo(fallback));
                Assert.That(e.InnerException, Is.TypeOf<BadImageFormatException>());
                Assert.That(e.InnerException!.Message, Does.Contain($"'{fallback}' has no arkiv_abi_version export"));
                Assert.That(Directory.Exists(store), Is.False, "no store was opened");
            }
        }
        finally
        {
            AppContext.SetData(BaseDirectoryKey, baseDirectory);
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Configures the bindings, in a load context of their own, with <paramref name="library"/>, and expects the first open to refuse it.</summary>
    private static void AssertRefusedBeforeOpening(string library, string found)
    {
        string root = NewDirectory();
        AssemblyLoadContext context = NewContext();
        try
        {
            Type native = Bindings(context, typeof(ArkivNative).Assembly.Location);
            native.GetMethod(nameof(ArkivNative.Configure))!.Invoke(null, [library]);
            string store = Path.Combine(root, "store");

            TargetInvocationException e = Assert.Throws<TargetInvocationException>(() => native.GetMethod(nameof(ArkivNative.Open))!.Invoke(null, [ArkivNativeTests.Genesis, store]))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(e.InnerException, Is.TypeOf<BadImageFormatException>());
                Assert.That(e.InnerException!.Message, Does.Contain(found));
                Assert.That(((BadImageFormatException)e.InnerException).FileName, Is.EqualTo(Path.GetFullPath(library)));
                Assert.That(Directory.Exists(store), Is.False, "no store was opened");
            }
        }
        finally
        {
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }

    private static AssemblyLoadContext NewContext() => new($"arkiv-loader-{Guid.NewGuid():N}", isCollectible: true);

    /// <summary>The bindings' assembly loaded from <paramref name="location"/> into <paramref name="context"/>: its native interop type.</summary>
    private static Type Bindings(AssemblyLoadContext context, string location) =>
        context.LoadFromAssemblyPath(location).GetType(typeof(ArkivNative).FullName!, throwOnError: true)!;

    /// <summary>The library the bindings' instance <paramref name="native"/> is configured to load.</summary>
    private static object? LibraryPath(Type native) => native.GetField("_libraryPath", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);

    private static string NewDirectory() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"arkiv-loader-{Guid.NewGuid():N}")).FullName;
}
