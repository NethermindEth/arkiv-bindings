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

/// <summary>What a native call came to.</summary>
public enum ArkivStatus
{
    /// <summary>It succeeded.</summary>
    Ok = 0,
    /// <summary>The block executed to another state root than its header's; the message is the root reached.</summary>
    StateRootMismatch = 1,
    /// <summary>Arkiv refuses the block, or the transaction of a build.</summary>
    InvalidBlock = 2,
    /// <summary>The store's head is not the block's parent, or not the commit a read asks for.</summary>
    NotOnHead = 3,
    /// <summary>An argument is unusable, such as a closed handle.</summary>
    BadInput = 4,
    /// <summary>The library or its store failed, whatever the input.</summary>
    Internal = 5,
    /// <summary>The caller stopped the work.</summary>
    Cancelled = 6,
}

/// <summary>What <see cref="ArkivNative.ExecuteBlock"/> does with a block that reaches its header's state root.</summary>
public enum ArkivApply
{
    /// <summary>Nothing.</summary>
    DryRun = 0,
    /// <summary>Commits it: the block becomes the store's head, for good.</summary>
    Commit = 1,
    /// <summary>Holds it uncommitted until <see cref="ArkivNative.Adopt"/>; a sibling can execute over the same head meanwhile.</summary>
    Hold = 2,
}

/// <summary>A native call that did not succeed.</summary>
public sealed class ArkivNativeException(ArkivStatus status, string message) : Exception($"{status}: {message}")
{
    /// <summary>What the call came to.</summary>
    public ArkivStatus Status { get; } = status;

    /// <summary>The library's own message.</summary>
    public string NativeMessage { get; } = message;
}

/// <summary>Arkiv's block executor and its GolemDB store.</summary>
/// <remarks>
/// A call that fails throws <see cref="ArkivNativeException"/>. Integers in the byte layouts are little-endian unless
/// stated otherwise. Blocks of one chain are executed and adopted one at a time; <see cref="Account"/>, <see cref="Call"/>
/// and <see cref="Rpc"/> may run beside that, beside builds and beside each other.
/// </remarks>
public static unsafe partial class ArkivNative
{
    private const string Library = "arkiv_ffi";
    private const int AddressLength = 20;
    private const int HashLength = 32;
    private const int ControlLength = 2;

    /// <summary>The version of the library's interface these bindings are written for.</summary>
    internal const uint AbiVersion = 4;

    static ArkivNative()
    {
        AssemblyLoadContext context = AssemblyLoadContext.GetLoadContext(typeof(ArkivNative).Assembly)!;
        context.ResolvingUnmanagedDll += OnResolvingUnmanagedDll;
        // The handler keeps a collectible context alive. The others only unload as the process exits, when a first Close
        // may still need the handler.
        if (context.IsCollectible) context.Unloading += static context => context.ResolvingUnmanagedDll -= OnResolvingUnmanagedDll;
    }

    /// <summary>Loads the library and checks its version, as <see cref="Open"/> does first.</summary>
    /// <exception cref="DllNotFoundException">There is no library for this platform, or it does not load.</exception>
    /// <exception cref="BadImageFormatException">The library is of another version or architecture.</exception>
    /// <exception cref="EntryPointNotFoundException">Another library has its name.</exception>
    public static void EnsureLoaded() => RequireVersion(arkiv_abi_version());

    /// <summary>
    /// Opens the chain of a genesis file over the store in <paramref name="directory"/>, which is created when missing;
    /// null opens a store in memory.
    /// </summary>
    /// <returns><c>handle (u64) | genesis state root (32) | genesis block hash (32)</c></returns>
    public static byte[] Open(string genesisJson, string? directory)
    {
        if (directory is not null) ArgumentException.ThrowIfNullOrEmpty(directory);
        EnsureLoaded();
        byte[] genesis = Encoding.UTF8.GetBytes(genesisJson);
        byte[] dir = Encoding.UTF8.GetBytes(directory ?? string.Empty);
        fixed (byte* g = genesis)
        fixed (byte* d = dir)
        {
            int status = arkiv_open(g, (nuint)genesis.Length, d, (nuint)dir.Length, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Closes a handle from <see cref="Open"/>, whose store stays open until the calls and builds still running on it end;
    /// one already closed is ignored.
    /// </summary>
    [LibraryImport(Library, EntryPoint = "arkiv_close")]
    public static partial void Close(ulong handle);

    /// <summary>
    /// The store's head. The committed block is the one the store opens at again; it is older than the latest after
    /// blocks without a transaction, which change no state and are not committed.
    /// </summary>
    /// <returns><c>commit (u64) | latest block hash (32) | state root (32) | committed block hash (32)</c></returns>
    public static byte[] Head(ulong handle)
    {
        int status = arkiv_head(handle, out byte* ptr, out nuint len);
        return Take(status, ptr, len);
    }

    /// <summary>
    /// Executes a block on the store's head, given its transactions' senders (20 bytes each, in order), and applies it as
    /// <paramref name="apply"/> says when it reaches its header's state root.
    /// </summary>
    /// <returns>
    /// The accounts the block wrote and the entities it touched are empty after a dry run.
    /// <code>
    /// state root (32) | gas used (u64) | requests empty (u8) | receipts | accounts | entities
    /// receipts: count (u32), then of each: success (u8) | cumulative gas (u64) | log count (u32) | logs
    /// log:      address (20) | topic count (u32) | topics (32 each) | data length (u32) | data
    /// accounts: count (u32), then of each: address (20) | balance (32, big-endian) | nonce (u64)
    /// entities: count (u32), then of each: key (32) | JSON length (i32, -1 for an entity that is gone) | JSON
    /// </code>
    /// </returns>
    public static byte[] ExecuteBlock(ulong handle, ReadOnlySpan<byte> blockRlp, ReadOnlySpan<byte> senders, ArkivApply apply)
    {
        fixed (byte* b = blockRlp)
        fixed (byte* s = senders)
        {
            int status = arkiv_execute_block(handle, b, (nuint)blockRlp.Length, s, (nuint)senders.Length, (int)apply, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>Commits a block held by <see cref="ExecuteBlock"/> and drops the others held at its height or below.</summary>
    public static void Adopt(ulong handle, ReadOnlySpan<byte> blockHash)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(blockHash.Length, HashLength);
        fixed (byte* h = blockHash)
        {
            int status = arkiv_adopt(handle, h, out byte* ptr, out nuint len);
            Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Reads an account at <paramref name="commit"/>, which has to be the store's head until the read ends
    /// (<see cref="ArkivStatus.NotOnHead"/>).
    /// </summary>
    /// <returns><c>exists (u8) | balance (32, big-endian) | nonce (u64)</c></returns>
    public static byte[] Account(ulong handle, ulong commit, ReadOnlySpan<byte> address)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(address.Length, AddressLength);
        fixed (byte* a = address)
        {
            int status = arkiv_account(handle, commit, a, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Runs a call at <paramref name="commit"/>, as <see cref="Account"/> reads, and commits nothing. The request is JSON:
    /// <c>from, to, data, value, gas, gasPrice, nonce, blockNumber, timestamp, baseFee, blockGasLimit, beneficiary</c>, and
    /// <c>heldBlockHash</c> for a call that is valid only while that block is held.
    /// </summary>
    /// <returns>JSON: <c>status</c> (<c>success</c>, <c>revert</c> or <c>halt</c>)<c>, gasUsed, output, error</c></returns>
    public static byte[] Call(ulong handle, ulong commit, ReadOnlySpan<byte> requestJson)
    {
        fixed (byte* r = requestJson)
        {
            int status = arkiv_call(handle, commit, r, (nuint)requestJson.Length, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Answers an <c>arkiv_*</c> JSON-RPC method at <paramref name="commit"/>, as <see cref="Account"/> reads;
    /// <paramref name="headNumber"/> is the number of that commit's block.
    /// </summary>
    /// <returns>JSON: <c>result</c> or <c>error</c></returns>
    public static byte[] Rpc(ulong handle, ulong commit, string method, string parametersJson, ulong headNumber)
    {
        byte[] m = Encoding.UTF8.GetBytes(method);
        byte[] p = Encoding.UTF8.GetBytes(parametersJson);
        fixed (byte* mp = m)
        fixed (byte* pp = p)
        {
            int status = arkiv_rpc(handle, commit, mp, (nuint)m.Length, pp, (nuint)p.Length, headNumber, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Writes the state of a store to <paramref name="file"/>, which must not exist. <paramref name="directory"/> holds a
    /// copy of the store's <c>mdbx.dat</c> that nothing has open.
    /// </summary>
    /// <remarks>
    /// <paramref name="control"/> is null or two values for another thread, which uses <see cref="Volatile"/> on them
    /// during the call: it sets the first to 1 to stop the work (<see cref="ArkivStatus.Cancelled"/>), and reads the rows
    /// done so far from the second. They are added to what the array holds, so each call needs a new array or one set to
    /// zero. A failure may leave an unfinished file.
    /// </remarks>
    /// <returns><c>commit (u64) | state root (32) | rows (u64) | bytes (u64)</c></returns>
    public static byte[] ExportState(string directory, string file, long[]? control)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentException.ThrowIfNullOrEmpty(file);
        if (control is not null) ArgumentOutOfRangeException.ThrowIfNotEqual(control.Length, ControlLength);
        EnsureLoaded();
        byte[] dir = Encoding.UTF8.GetBytes(directory);
        byte[] target = Encoding.UTF8.GetBytes(file);
        fixed (byte* d = dir)
        fixed (byte* f = target)
        fixed (long* c = control)
        {
            int status = arkiv_export_state(d, (nuint)dir.Length, f, (nuint)target.Length, c, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Creates a store in <paramref name="directory"/>, missing or empty, from a file of <see cref="ExportState"/>. The
    /// store opens at the block <paramref name="blockHash"/>, whose header has <paramref name="stateRoot"/>.
    /// </summary>
    /// <remarks>
    /// A file that is not that state fails with <see cref="ArkivStatus.BadInput"/>, and so does one of a chain with another
    /// genesis state and the state of genesis, where a new store is already. A directory that is not empty is refused and
    /// left as it is. What another failed import leaves can be deleted: it does not open as a store, or opens at genesis
    /// when the import failed in its first step. <paramref name="control"/> is as for <see cref="ExportState"/>, but the
    /// stop is seen between batches of rows, which can take seconds, and a row counts each time it is read and each time
    /// it is written.
    /// </remarks>
    /// <returns><c>commit (u64)</c>, then of each account: <c>address (20) | balance (32, big-endian) | nonce (u64)</c></returns>
    public static byte[] ImportState(string genesisJson, string file, string directory, ReadOnlySpan<byte> blockHash, ReadOnlySpan<byte> stateRoot, long[]? control)
    {
        ArgumentException.ThrowIfNullOrEmpty(file);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentOutOfRangeException.ThrowIfNotEqual(blockHash.Length, HashLength);
        ArgumentOutOfRangeException.ThrowIfNotEqual(stateRoot.Length, HashLength);
        if (control is not null) ArgumentOutOfRangeException.ThrowIfNotEqual(control.Length, ControlLength);
        EnsureLoaded();
        byte[] genesis = Encoding.UTF8.GetBytes(genesisJson);
        byte[] source = Encoding.UTF8.GetBytes(file);
        byte[] dir = Encoding.UTF8.GetBytes(directory);
        fixed (byte* g = genesis)
        fixed (byte* f = source)
        fixed (byte* d = dir)
        fixed (byte* h = blockHash)
        fixed (byte* r = stateRoot)
        fixed (long* c = control)
        {
            int status = arkiv_import_state(g, (nuint)genesis.Length, f, (nuint)source.Length, d, (nuint)dir.Length, h, r, c, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>Names the expired entities that block <paramref name="block"/>, the next one, has to purge.</summary>
    /// <returns>32 bytes per entity key</returns>
    public static byte[] PurgeKeys(ulong handle, ulong block)
    {
        int status = arkiv_purge_keys(handle, block, out byte* ptr, out nuint len);
        return Take(status, ptr, len);
    }

    /// <summary>
    /// Begins to build a block with the given header on the store's head, and returns the session to end with
    /// <see cref="BuildFinish"/> or <see cref="BuildAbort"/>.
    /// </summary>
    public static ulong BuildBegin(ulong handle, ReadOnlySpan<byte> headerRlp)
    {
        fixed (byte* h = headerRlp)
        {
            int status = arkiv_build_begin(handle, h, (nuint)headerRlp.Length, out byte* ptr, out nuint len);
            return BinaryPrimitives.ReadUInt64LittleEndian(Take(status, ptr, len));
        }
    }

    /// <summary>
    /// Adds an EIP-2718 transaction to a build. The build goes on without one Arkiv refuses
    /// (<see cref="ArkivStatus.InvalidBlock"/>); after another failure of the executor it can only be aborted.
    /// </summary>
    /// <returns>The transaction's receipt, laid out as in <see cref="ExecuteBlock"/></returns>
    public static byte[] BuildApply(ulong session, ReadOnlySpan<byte> tx, ReadOnlySpan<byte> sender)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(sender.Length, AddressLength);
        fixed (byte* t = tx)
        fixed (byte* s = sender)
        {
            int status = arkiv_build_apply(session, t, (nuint)tx.Length, s, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>Ends a build and computes the state root for its header, without committing the block.</summary>
    /// <returns>The block's result, laid out as in <see cref="ExecuteBlock"/>, without accounts and entities</returns>
    public static byte[] BuildFinish(ulong session)
    {
        int status = arkiv_build_finish(session, out byte* ptr, out nuint len);
        return Take(status, ptr, len);
    }

    /// <summary>Abandons a build; one that has ended is ignored.</summary>
    [LibraryImport(Library, EntryPoint = "arkiv_build_abort")]
    public static partial void BuildAbort(ulong session);

    [LibraryImport(Library)]
    private static partial uint arkiv_abi_version();

    [LibraryImport(Library)]
    private static partial void arkiv_free(byte* ptr, nuint len);

    [LibraryImport(Library)]
    private static partial int arkiv_open(byte* genesis, nuint genesisLen, byte* dir, nuint dirLen, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_head(ulong handle, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_execute_block(ulong handle, byte* block, nuint blockLen, byte* senders, nuint sendersLen, int apply, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_adopt(ulong handle, byte* hash, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_account(ulong handle, ulong commit, byte* address, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_call(ulong handle, ulong commit, byte* request, nuint requestLen, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_rpc(ulong handle, ulong commit, byte* method, nuint methodLen, byte* parameters, nuint parametersLen, ulong headNumber, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_export_state(byte* dir, nuint dirLen, byte* file, nuint fileLen, long* control, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_import_state(byte* genesis, nuint genesisLen, byte* file, nuint fileLen, byte* dir, nuint dirLen, byte* hash, byte* stateRoot, long* control, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_purge_keys(ulong handle, ulong block, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_build_begin(ulong handle, byte* header, nuint headerLen, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_build_apply(ulong session, byte* tx, nuint txLen, byte* sender, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_build_finish(ulong session, out byte* outPtr, out nuint outLen);

    /// <summary>Copies a returned buffer, gives it back to the library, and throws unless the call succeeded.</summary>
    private static byte[] Take(int status, byte* ptr, nuint len)
    {
        byte[] bytes;
        try
        {
            bytes = new ReadOnlySpan<byte>(ptr, checked((int)len)).ToArray();
        }
        finally
        {
            arkiv_free(ptr, len);
        }
        return status == (int)ArkivStatus.Ok ? bytes : throw new ArkivNativeException((ArkivStatus)status, Encoding.UTF8.GetString(bytes));
    }

    /// <summary>Refuses a library of another version.</summary>
    internal static void RequireVersion(uint version)
    {
        if (version != AbiVersion)
        {
            throw new BadImageFormatException($"The loaded {Library} library has ABI version {version}, but this Nethermind.Arkiv.Bindings needs version {AbiVersion}.");
        }
    }

    /// <summary>Loads the package's own library when the runtime loads none from beside the application.</summary>
    private static nint OnResolvingUnmanagedDll(Assembly assembly, string name)
    {
        if (assembly != typeof(ArkivNative).Assembly || name != Library) return 0;

        (string? platform, string extension) = OperatingSystem.IsLinux() ? ("linux", "so") : OperatingSystem.IsMacOS() ? ("osx", "dylib") : (null, "");
        Architecture architecture = RuntimeInformation.ProcessArchitecture;
        if (platform is null || architecture is not (Architecture.X64 or Architecture.Arm64))
        {
            throw new DllNotFoundException($"Nethermind.Arkiv.Bindings has no native library for {RuntimeInformation.RuntimeIdentifier}, only for linux-x64, linux-arm64, osx-x64 and osx-arm64.");
        }
        string directory = Path.GetDirectoryName(assembly.Location) ?? AppContext.BaseDirectory;
        string path = Path.Combine(directory, "runtimes", $"{platform}-{architecture.ToString().ToLowerInvariant()}", "native", $"lib{name}.{extension}");
        // Without a file here, the runtime says why it could not load the library itself.
        return File.Exists(path) ? NativeLibrary.Load(path) : 0;
    }
}
