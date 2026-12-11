// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Threading;

namespace Nethermind.Arkiv.Native;

/// <summary>What a call into the native library came to; mirrors <c>arkiv_ffi::Status</c>.</summary>
public enum ArkivStatus
{
    Ok = 0,
    StateRootMismatch = 1,
    InvalidBlock = 2,
    NotOnHead = 3,
    BadInput = 4,
    Internal = 5,
}

/// <summary>What <see cref="ArkivNative.ExecuteBlock"/> does with a block that executes to its header's root; mirrors <c>arkiv_ffi::Apply</c>.</summary>
public enum ArkivApply
{
    /// <summary>Nothing: the store does not change.</summary>
    DryRun = 0,
    /// <summary>Commit it: the block becomes the store's head.</summary>
    Commit = 1,
    /// <summary>
    /// Hold it, sealed and uncommitted, until <see cref="ArkivNative.Adopt"/> commits it. A sibling then executes over
    /// the same head, and whichever block is adopted commits while the other leaves no trace: GolemDB has no rewind, so
    /// a committed block could only be replaced by restoring the store from a copy.
    /// </summary>
    Hold = 2,
}

/// <summary>A native call that did not succeed, with the native side's message.</summary>
public sealed class ArkivNativeException(ArkivStatus status, string message) : Exception($"{status}: {message}")
{
    public ArkivStatus Status { get; } = status;
    public string NativeMessage { get; } = message;
}

/// <summary>
/// The C ABI of <c>libarkiv_ffi</c> (<c>native/arkiv-ffi</c>): Arkiv's own executor and GolemDB store, built from the
/// Arkiv release this package's version names. Every buffer the library returns is copied out and freed here, so
/// nothing native outlives a call; a failed call throws <see cref="ArkivNativeException"/>.
/// </summary>
/// <remarks>
/// Integers in the byte layouts below are little-endian unless stated otherwise.
/// <para>
/// The library must be of <see cref="AbiVersion"/>: the first <see cref="Open"/> checks it before any store opens, and
/// refuses a library of another version, or one without the <c>arkiv_abi_version</c> export, naming the library and the
/// version these bindings need. <see cref="Configure"/> chooses which library loads.
/// </para>
/// <para>
/// A handle is a number the library checks, not a pointer: an unknown, closed or twice-closed handle fails the call
/// with <see cref="ArkivStatus.BadInput"/>. A call in progress keeps its chain alive through a concurrent
/// <see cref="Close"/>, and so does a build until it is finished or aborted.
/// </para>
/// <para>
/// A commit or a hold (<see cref="ExecuteBlock"/> with <see cref="ArkivApply.Commit"/> or <see cref="ArkivApply.Hold"/>)
/// and <see cref="Adopt"/> must not run concurrently with any other call on the same chain: they move the head that
/// reads and executions run against. Everything else may run concurrently, dry runs and builds of the same block
/// included.
/// </para>
/// </remarks>
public static unsafe partial class ArkivNative
{
    private const string Library = "arkiv_ffi";
    private const int AddressLength = 20;
    private const int HashLength = 32;

    /// <summary>
    /// The <c>arkiv_ffi::ABI_VERSION</c> these bindings are written for: the library's calls, their arguments and wire
    /// formats, and what each status means.
    /// </summary>
    public const uint AbiVersion = 3;

    /// <summary>The library's file name on this platform.</summary>
    internal static readonly string LibraryFileName =
        OperatingSystem.IsMacOS() ? $"lib{Library}.dylib" : OperatingSystem.IsWindows() ? $"{Library}.dll" : $"lib{Library}.so";

    private static readonly Lock ConfigureLock = new();
    private static bool _configured;

    /// <summary>The library this assembly loads; null leaves the search to the runtime's loader.</summary>
    private static string? _libraryPath;

    private static volatile bool _abiChecked;

    static ArkivNative() =>
        (AssemblyLoadContext.GetLoadContext(typeof(ArkivNative).Assembly) ?? AssemblyLoadContext.Default).ResolvingUnmanagedDll += OnResolvingUnmanagedDll;

    /// <summary>Points the loader at <paramref name="path"/>, or, when null, at the library <see cref="ResolveLibraryPath"/> finds.</summary>
    /// <remarks>
    /// Call it before the first call into the library. The first configuration that succeeds selects the library for
    /// this loaded assembly, and a later one does not change it; each <paramref name="path"/> given, later ones too, must
    /// name a file. A relative path, a bare file name included, is taken against the working directory at that moment and
    /// kept as the absolute path of the file found there, so the loader opens that file rather than searching by name. A
    /// configured library that cannot be loaded fails with its path and the loader's reason: the runtime's own search,
    /// which would load whatever library of that name it finds, is used only when no path is configured. Without a
    /// configured path or a library <see cref="ResolveLibraryPath"/> finds, the runtime's loader searches, and then the
    /// package's own library is loaded from <c>runtimes/&lt;rid&gt;/native</c> beside this assembly.
    /// </remarks>
    /// <exception cref="FileNotFoundException">There is no file at <paramref name="path"/>: nothing is configured.</exception>
    public static void Configure(string? path)
    {
        if (path is not null && !File.Exists(path))
        {
            throw new FileNotFoundException($"There is no Arkiv native library at '{path}'.", path);
        }
        lock (ConfigureLock)
        {
            if (_configured) return;
            string? configured = path is null ? null : Path.GetFullPath(path);
            _libraryPath = ResolveLibraryPath(configured, typeof(ArkivNative).Assembly.Location, AppContext.BaseDirectory, Environment.ProcessPath);
            NativeLibrary.SetDllImportResolver(typeof(ArkivNative).Assembly, Resolve);
            _configured = true;
        }
    }

    /// <summary>
    /// The library to load: <paramref name="path"/> when configured; otherwise the first library file (<c>libarkiv_ffi.so</c>
    /// on Linux, <c>libarkiv_ffi.dylib</c> on macOS) beside this assembly, in the application's base directory, or beside
    /// the executable (a single-file application can extract its assemblies elsewhere, as its bundle says, and then the
    /// first two are the extraction directory); null when none has one, which leaves the search to the runtime's loader.
    /// </summary>
    internal static string? ResolveLibraryPath(string? path, string? assemblyLocation, string applicationBaseDirectory, string? executablePath)
    {
        if (path is not null) return path;

        foreach (string? directory in (ReadOnlySpan<string?>)[DirectoryOf(assemblyLocation), applicationBaseDirectory, DirectoryOf(executablePath)])
        {
            if (string.IsNullOrEmpty(directory)) continue;
            string candidate = Path.Combine(directory, LibraryFileName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;

        static string? DirectoryOf(string? file) => string.IsNullOrEmpty(file) ? null : Path.GetDirectoryName(file);
    }

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath) =>
        name == Library && _libraryPath is { } path ? NativeLibrary.Load(path) : nint.Zero;

    /// <summary>
    /// Finds the package's library under <c>runtimes/&lt;rid&gt;/native</c> beside the assembly, where a build that is not
    /// RID-specific puts it, once the runtime's own search has failed. Never in place of a configured library.
    /// </summary>
    private static nint OnResolvingUnmanagedDll(Assembly context, string name)
    {
        if (context != typeof(ArkivNative).Assembly || !Library.Equals(name, StringComparison.Ordinal) || _libraryPath is not null) return nint.Zero;

        string platform = RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx"
            : RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win"
            : throw new PlatformNotSupportedException();
        string arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

        return NativeLibrary.Load($"runtimes/{platform}-{arch}/native/{LibraryFileName}", context, DllImportSearchPath.AssemblyDirectory);
    }

    [LibraryImport(Library)]
    private static partial uint arkiv_abi_version();

    [LibraryImport(Library)]
    private static partial int arkiv_open(byte* genesis, nuint genesisLen, byte* dir, nuint dirLen, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial void arkiv_close(ulong handle);

    [LibraryImport(Library)]
    private static partial void arkiv_free(byte* ptr, nuint len);

    [LibraryImport(Library)]
    private static partial int arkiv_head(ulong handle, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_execute_block(ulong handle, byte* block, nuint blockLen, byte* senders, nuint sendersLen, int apply, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_adopt(ulong handle, byte* hash, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_account(ulong handle, byte* address, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_call(ulong handle, byte* request, nuint requestLen, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_rpc(ulong handle, byte* method, nuint methodLen, byte* parameters, nuint parametersLen, ulong headNumber, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_purge_keys(ulong handle, ulong block, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_build_begin(ulong handle, byte* header, nuint headerLen, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_build_apply(ulong session, byte* tx, nuint txLen, byte* sender, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_build_report_accounts(ulong session, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_build_finish(ulong session, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial void arkiv_build_abort(ulong session);

    [LibraryImport(Library)]
    private static partial int arkiv_store_accounts(byte* dir, nuint dirLen, out byte* outPtr, out nuint outLen);

    private static readonly Action<IntPtr, nuint> Free = static (ptr, len) => arkiv_free((byte*)ptr, len);

    private static void RequireLength(ReadOnlySpan<byte> value, int length, string what, string name)
    {
        if (value.Length != length) throw new ArgumentException($"{what} is {length} bytes, not {value.Length}.", name);
    }

    /// <summary>Copies the returned buffer out, frees it, and throws for any status but <see cref="ArkivStatus.Ok"/>.</summary>
    private static byte[] Take(int status, byte* ptr, nuint len) => Take(status, (IntPtr)ptr, len, Free);

    /// <summary>
    /// Copies the returned buffer out and throws for any status but <see cref="ArkivStatus.Ok"/>; <paramref name="free"/>
    /// gets the buffer back once, with the length the library gave, whether or not it could be copied.
    /// </summary>
    internal static byte[] Take(int status, IntPtr ptr, nuint len, Action<IntPtr, nuint> free)
    {
        byte[] bytes;
        try
        {
            bytes = len == 0 ? []
                : len <= (nuint)Array.MaxLength ? new ReadOnlySpan<byte>((void*)ptr, (int)len).ToArray()
                : throw new FormatException($"Arkiv's native library returned {len} bytes, more than an array holds");
        }
        finally
        {
            free(ptr, len);
        }
        return status == (int)ArkivStatus.Ok ? bytes : throw new ArkivNativeException((ArkivStatus)status, Encoding.UTF8.GetString(bytes));
    }

    /// <summary>
    /// Opens a chain from its genesis file (with <c>config.arkiv.golemdb</c>) over the GolemDB store in
    /// <paramref name="directory"/>, created and seeded with genesis when empty; null opens an in-memory store.
    /// </summary>
    /// <returns><c>handle (8) ‖ genesis state root (32) ‖ genesis block hash (32)</c>.</returns>
    /// <exception cref="DllNotFoundException">The library could not be loaded: the message names it and gives the loader's reason.</exception>
    /// <exception cref="BadImageFormatException">
    /// The library is not one these bindings can use: it could not be loaded as a library, or it is of another ABI version
    /// than <see cref="AbiVersion"/>, or it has no <c>arkiv_abi_version</c> export (it predates versioning). Nothing is
    /// opened.
    /// </exception>
    public static byte[] Open(string genesisJson, string? directory)
    {
        byte[] genesis = Encoding.UTF8.GetBytes(genesisJson);
        byte[] dir = Encoding.UTF8.GetBytes(directory ?? string.Empty);
        CheckAbi();
        fixed (byte* g = genesis)
        fixed (byte* d = dir)
        {
            int status = arkiv_open(g, (nuint)genesis.Length, d, (nuint)dir.Length, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Refuses a loaded library that is not of <see cref="AbiVersion"/>, and reports one that cannot be loaded with the
    /// loader's reason. After the first successful check the loaded assembly does not check again.
    /// </summary>
    private static void CheckAbi()
    {
        if (_abiChecked) return;
        uint? actual;
        try
        {
            actual = arkiv_abi_version();
        }
        catch (EntryPointNotFoundException)
        {
            actual = null;
        }
        catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException)
        {
            string library = _libraryPath is { } path ? $"'{path}'" : $"the loader's search for {LibraryFileName}";
            string message = $"Arkiv's native library could not be loaded from {library}: {LoaderReason(exception)}";
            throw exception is BadImageFormatException ? new BadImageFormatException(message, _libraryPath, exception) : new DllNotFoundException(message, exception);
        }
        EnsureAbi(actual, _libraryPath ?? Library);
        _abiChecked = true;
    }

    /// <summary>The loader's account of why the library did not load.</summary>
    /// <remarks>
    /// On Linux the runtime leaves the loader's reason (<c>dlerror</c>) out of the first failed load in a process. For a
    /// <see cref="DllNotFoundException"/> over a configured library the loader is asked once more, directly, and gives its
    /// reason; any other failure, or one of the runtime's own search, is reported as it came.
    /// </remarks>
    private static string LoaderReason(Exception exception)
    {
        if (exception is DllNotFoundException && _libraryPath is { } path)
        {
            try
            {
                NativeLibrary.Free(NativeLibrary.Load(path));
            }
            catch (DllNotFoundException again)
            {
                return again.Message.TrimEnd();
            }
        }
        return exception.Message.TrimEnd();
    }

    /// <summary>
    /// Throws unless <paramref name="actual"/>, the version <paramref name="library"/> reports (null when it has no
    /// <c>arkiv_abi_version</c>, as libraries before versioning do not), is <see cref="AbiVersion"/>.
    /// </summary>
    internal static void EnsureAbi(uint? actual, string library)
    {
        if (actual == AbiVersion) return;
        string found = actual is { } version ? $"is of ABI version {version}" : "has no arkiv_abi_version export (it predates versioning)";
        throw new BadImageFormatException($"Arkiv's native library '{library}' {found}, but these bindings need ABI version {AbiVersion}.", library);
    }

    /// <summary>
    /// Closes a handle from <see cref="Open"/>; it must not be used again. An unknown or already closed handle is ignored.
    /// The close waits for nothing: a call still running on the chain, and a build begun on it until it is finished or
    /// aborted, keep the store open, which closes once the last of them ends.
    /// </summary>
    public static void Close(ulong handle) => arkiv_close(handle);

    /// <summary>The store's head.</summary>
    /// <returns>
    /// <c>commit number (8) ‖ latest block hash (32) ‖ state root (32) ‖ head commit's block hash (32)</c>. The latest block
    /// is the last one applied; the head commit's is the block the store's files hold, and so what a copy of them reopens
    /// at. They differ after blocks that changed nothing, which are kept in memory only.
    /// </returns>
    public static byte[] Head(ulong handle)
    {
        int status = arkiv_head(handle, out byte* ptr, out nuint len);
        return Take(status, ptr, len);
    }

    /// <summary>
    /// Executes a block (its RLP) on the store's head, given its transactions' senders (20 bytes each, in order), and when
    /// the state root reached is the header's, applies it as <paramref name="apply"/> says.
    /// </summary>
    /// <returns>
    /// The block's result: <c>state root (32) ‖ gas used (8) ‖ requests empty (1) ‖ receipts ‖ accounts written ‖
    /// entities touched</c>, as <c>native/arkiv-ffi/src/wire.rs</c> lays it out. The accounts and entities are read from
    /// the block's own state, so a held block reports what it will commit.
    /// </returns>
    /// <exception cref="ArkivNativeException">
    /// <see cref="ArkivStatus.StateRootMismatch"/> (the message is the root reached); <see cref="ArkivStatus.InvalidBlock"/>
    /// when the block does not decode, a transaction was refused or execution failed; <see cref="ArkivStatus.NotOnHead"/>
    /// when the block's parent is not the head; <see cref="ArkivStatus.BadInput"/> for a bad handle, a sender list that is
    /// not 20 bytes per sender, or another <paramref name="apply"/>; <see cref="ArkivStatus.Internal"/> when execution that
    /// ran a transaction sealed no state. Nothing is applied on any of them.
    /// </exception>
    /// <remarks>
    /// A block Arkiv charges nothing for (no transaction) changes no state and commits nothing, as on arkiv-reth; it
    /// becomes the head the next block builds on, in memory. After the process restarts the head is the last block that
    /// changed state, so the blocks applied since are applied again (each changes nothing). Held blocks are in memory
    /// too: after a restart they are executed again.
    /// </remarks>
    public static byte[] ExecuteBlock(ulong handle, ReadOnlySpan<byte> blockRlp, ReadOnlySpan<byte> senders, ArkivApply apply)
    {
        fixed (byte* b = blockRlp)
        fixed (byte* s = senders)
        {
            int status = arkiv_execute_block(handle, b, (nuint)blockRlp.Length, s, (nuint)senders.Length, (int)apply, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Commits the block <paramref name="blockHash"/> (32 bytes), held by <see cref="ExecuteBlock"/>: it becomes the
    /// store's head, and every other block held at its height or below is dropped.
    /// </summary>
    /// <exception cref="ArkivNativeException">
    /// <see cref="ArkivStatus.NotOnHead"/> when the block is not held over the store's head (never held, dropped by an
    /// earlier adoption, or held before a restart): execute it again to apply it.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="blockHash"/> is not 32 bytes.</exception>
    public static void Adopt(ulong handle, ReadOnlySpan<byte> blockHash)
    {
        // The native side reads 32 bytes from the pointer, unchecked.
        RequireLength(blockHash, HashLength, "A block hash", nameof(blockHash));
        fixed (byte* h = blockHash)
        {
            int status = arkiv_adopt(handle, h, out byte* ptr, out nuint len);
            Take(status, ptr, len);
        }
    }

    /// <summary>An account at the head.</summary>
    /// <returns><c>exists (1) ‖ balance (32, big-endian) ‖ nonce (8)</c>.</returns>
    /// <exception cref="ArgumentException"><paramref name="address"/> is not 20 bytes.</exception>
    public static byte[] Account(ulong handle, ReadOnlySpan<byte> address)
    {
        // The native side reads 20 bytes from the pointer, unchecked.
        RequireLength(address, AddressLength, "An address", nameof(address));
        fixed (byte* a = address)
        {
            int status = arkiv_account(handle, a, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Runs a call without committing (<c>eth_call</c>, <c>eth_estimateGas</c>) on the committed head's state, under the
    /// block fields the request carries (its number included, which may simulate another block).
    /// </summary>
    /// <param name="handle">An open chain.</param>
    /// <param name="requestJson">
    /// The call, as JSON: <c>from, to, data, value, gas, gasPrice, nonce, blockNumber, timestamp, baseFee, blockGasLimit,
    /// beneficiary</c>, and <c>heldBlockHash</c> for a call at a block held over the head (<see cref="ArkivApply.Hold"/>),
    /// which is accepted only while that block is held there.
    /// </param>
    /// <returns>JSON: <c>{ status: success | revert | halt, gasUsed, output, error }</c>.</returns>
    /// <exception cref="ArkivNativeException">
    /// <see cref="ArkivStatus.NotOnHead"/> when <c>heldBlockHash</c> names a block not held over the head.
    /// </exception>
    public static byte[] Call(ulong handle, ReadOnlySpan<byte> requestJson)
    {
        fixed (byte* r = requestJson)
        {
            int status = arkiv_call(handle, r, (nuint)requestJson.Length, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>An <c>arkiv_*</c> JSON-RPC method answered at the head, numbered <paramref name="headNumber"/>.</summary>
    /// <returns>JSON holding <c>result</c> or <c>error</c>, as arkiv-reth answers.</returns>
    public static byte[] Rpc(ulong handle, string method, string parametersJson, ulong headNumber)
    {
        byte[] m = Encoding.UTF8.GetBytes(method);
        byte[] p = Encoding.UTF8.GetBytes(parametersJson);
        fixed (byte* mp = m)
        fixed (byte* pp = p)
        {
            int status = arkiv_rpc(handle, mp, (nuint)m.Length, pp, (nuint)p.Length, headNumber, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>Every account of the GolemDB store in <paramref name="directory"/>, which must not be open in this process.</summary>
    /// <returns>20 bytes per account.</returns>
    public static byte[] StoreAccounts(string directory)
    {
        byte[] dir = Encoding.UTF8.GetBytes(directory);
        fixed (byte* d = dir)
        {
            int status = arkiv_store_accounts(d, (nuint)dir.Length, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>The entity keys the protocol purge of block <paramref name="block"/> names, chosen at the head (its parent) as arkiv-reth chooses them.</summary>
    /// <returns>32 bytes per key.</returns>
    public static byte[] PurgeKeys(ulong handle, ulong block)
    {
        int status = arkiv_purge_keys(handle, block, out byte* ptr, out nuint len);
        return Take(status, ptr, len);
    }

    /// <summary>Opens a build of the block whose header (RLP) is given; its parent must be the head.</summary>
    /// <returns>A session for <see cref="BuildApply"/> and <see cref="BuildReportAccounts"/>, then <see cref="BuildFinish"/> or <see cref="BuildAbort"/>.</returns>
    public static ulong BuildBegin(ulong handle, ReadOnlySpan<byte> headerRlp)
    {
        fixed (byte* h = headerRlp)
        {
            int status = arkiv_build_begin(handle, h, (nuint)headerRlp.Length, out byte* ptr, out nuint len);
            byte[] session = Take(status, ptr, len);
            return session.Length == sizeof(ulong)
                ? BinaryPrimitives.ReadUInt64LittleEndian(session)
                : throw new FormatException($"Arkiv's native library returned a build session of {session.Length} bytes, not {sizeof(ulong)}");
        }
    }

    /// <summary>Applies one EIP-2718 transaction from <paramref name="sender"/> (20 bytes) to an open build.</summary>
    /// <returns>Its receipt: <c>success (1) ‖ cumulative gas (8) ‖ logs</c>.</returns>
    /// <exception cref="ArkivNativeException">
    /// <see cref="ArkivStatus.InvalidBlock"/> with the reason Arkiv's executor refused the transaction (or could not decode
    /// it): the build goes on without it. <see cref="ArkivStatus.BadInput"/> for an unknown or finished session, reported
    /// before the request reaches any build. Any other status comes from the build itself and is fatal: the build is over,
    /// its <see cref="BuildFinish"/> fails, and <see cref="BuildAbort"/> ends the session.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="sender"/> is not 20 bytes.</exception>
    public static byte[] BuildApply(ulong session, ReadOnlySpan<byte> tx, ReadOnlySpan<byte> sender)
    {
        // The native side reads 20 bytes from the pointer, unchecked.
        RequireLength(sender, AddressLength, "A transaction sender", nameof(sender));
        fixed (byte* t = tx)
        fixed (byte* s = sender)
        {
            int status = arkiv_build_apply(session, t, (nuint)tx.Length, s, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Makes the build's <see cref="BuildFinish"/> report every account its block wrote, with the values the sealed block
    /// holds, as an executed block's result does; a build not asked reports none.
    /// </summary>
    public static void BuildReportAccounts(ulong session)
    {
        int status = arkiv_build_report_accounts(session, out byte* ptr, out nuint len);
        Take(status, ptr, len);
    }

    /// <summary>Finishes a build and seals its state without committing it; the session ends.</summary>
    /// <returns>
    /// The block's result, laid out as <see cref="ExecuteBlock"/>'s, whose root the block's header must carry: with the
    /// accounts the block wrote when <see cref="BuildReportAccounts"/> asked for them, and no entities.
    /// </returns>
    public static byte[] BuildFinish(ulong session)
    {
        int status = arkiv_build_finish(session, out byte* ptr, out nuint len);
        return Take(status, ptr, len);
    }

    /// <summary>Abandons a build; the session ends.</summary>
    public static void BuildAbort(ulong session) => arkiv_build_abort(session);
}
