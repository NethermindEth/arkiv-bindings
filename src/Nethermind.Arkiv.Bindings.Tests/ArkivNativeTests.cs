// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using NUnit.Framework;

namespace Nethermind.Arkiv.Native.Test;

/// <summary>The bindings over Rabdi's genesis and its recorded blocks 1-700.</summary>
[TestFixture, Parallelizable(ParallelScope.All), FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class ArkivNativeTests
{
    private const string GenesisHash = "a65a2b9e25129f0e8ccdf494dfd66ec744bdf400c806b832b1da86b0b939cbce";
    private const string GenesisRoot = "18f6f20576ca53378a20d9bf891eae550cdfdbc1473b05fe104e48f61720a9ec";
    private const int HeadLength = 8 + 3 * 32;

    private static readonly string Genesis = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "rabdi-genesis.json"));
    private static readonly RecordedBlock[] Blocks = LoadBlocks();

    private ulong _handle;

    private ulong Commit => BitConverter.ToUInt64(ArkivNative.Head(_handle));

    [SetUp]
    public void Open() => _handle = BitConverter.ToUInt64(ArkivNative.Open(Genesis, null));

    [TearDown]
    public void Close() => ArkivNative.Close(_handle);

    [Test]
    public void Opens_at_the_genesis_block()
    {
        byte[] opened = ArkivNative.Open(Genesis, null);
        byte[] head = ArkivNative.Head(_handle);
        ArkivNative.Close(BitConverter.ToUInt64(opened));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Convert.ToHexStringLower(opened.AsSpan(8)), Is.EqualTo(GenesisRoot + GenesisHash));
            Assert.That(head, Has.Length.EqualTo(HeadLength));
            Assert.That(Convert.ToHexStringLower(head.AsSpan(8)), Is.EqualTo(GenesisHash + GenesisRoot + GenesisHash));
        }
    }

    [Test]
    public void Executes_every_recorded_block_to_its_headers_root_and_gas()
    {
        foreach (RecordedBlock block in Blocks)
        {
            BlockResult result = Execute(block);
            Assert.That((result.StateRoot, result.GasUsed), Is.EqualTo((block.StateRoot, block.GasUsed)), $"block {block.Number}");
        }
        Assert.That(Convert.ToHexStringLower(ArkivNative.Head(_handle).AsSpan(40, 32)), Is.EqualTo(Blocks[^1].StateRoot));
    }

    [Test]
    public void A_held_block_commits_when_adopted()
    {
        byte[] hash = HashOf(Blocks[0]);
        byte[] genesis = ArkivNative.Head(_handle);

        Execute(Blocks[0], ArkivApply.Hold);
        Assert.That(ArkivNative.Head(_handle), Is.EqualTo(genesis), "a held block is not the head");
        Assert.That(Call(Blocks[0], hash), Is.EqualTo("success"), "a call may name the held block");

        ArkivNative.Adopt(_handle, hash);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ArkivNative.Head(_handle).AsSpan(8, 32).ToArray(), Is.EqualTo(hash));
            Assert.That(StatusOf(() => Call(Blocks[0], hash)), Is.EqualTo(ArkivStatus.NotOnHead), "no longer held");
            Assert.That(StatusOf(() => ArkivNative.Adopt(_handle, hash)), Is.EqualTo(ArkivStatus.NotOnHead), "no longer held");
        }
    }

    [Test]
    public void Reads_return_what_the_execution_reported()
    {
        BlockResult result = ExecuteUntil(static r => r.Accounts.Count > 0 && r.Entities.Any(static e => e.Json is not null), out RecordedBlock block);
        (byte[] address, byte[] balanceAndNonce) = result.Accounts[0];
        (byte[] key, string? json) = result.Entities.First(static e => e.Json is not null);

        byte[] account = ArkivNative.Account(_handle, Commit, address);
        using JsonDocument reported = JsonDocument.Parse(json!);
        using JsonDocument read = JsonDocument.Parse(ArkivNative.Rpc(_handle, Commit, "arkiv_getEntity", $"[\"0x{Convert.ToHexStringLower(key)}\"]", block.Number));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(account, Is.EqualTo((byte[])[1, .. balanceAndNonce]));
            Assert.That(JsonElement.DeepEquals(read.RootElement.GetProperty("result"), reported.RootElement), Is.True, "the entity");
            Assert.That(Call(block, null), Is.EqualTo("success"));
            Assert.That(StatusOf(() => ArkivNative.Account(_handle, Commit - 1, address)), Is.EqualTo(ArkivStatus.NotOnHead));
        }
    }

    [Test]
    public void Builds_a_block_to_its_headers_root()
    {
        RecordedBlock block = Blocks.First(static b => b.Senders.Length > 1);
        foreach (RecordedBlock parent in Blocks.TakeWhile(b => b != block)) Execute(parent);

        // In RLP the block, its header and its list of transactions each start with 0xf9 and a length of two bytes, and each
        // of these transactions with 0xb8 and a length of one.
        int at = 6 + BinaryPrimitives.ReadUInt16BigEndian(block.Rlp.AsSpan(4));
        ulong session = ArkivNative.BuildBegin(_handle, block.Rlp.AsSpan(3..at));
        at += 3;
        foreach (byte[] sender in block.Senders)
        {
            int start = at + 2;
            at = start + block.Rlp[at + 1];
            Assert.That(ArkivNative.BuildApply(session, block.Rlp.AsSpan(start..at), sender)[0], Is.EqualTo(1));
        }
        Assert.That(StatusOf(() => ArkivNative.BuildApply(session, [0xc0], block.Senders[0])), Is.EqualTo(ArkivStatus.InvalidBlock), "refused, and the build goes on");

        BlockResult built = BlockResult.Decode(ArkivNative.BuildFinish(session));
        ArkivNative.BuildAbort(session);
        Assert.That((built.StateRoot, built.GasUsed), Is.EqualTo((block.StateRoot, block.GasUsed)));
    }

    [Test]
    public void An_exported_state_imports_into_a_store_that_goes_on_from_its_block()
    {
        string directory = Directory.CreateTempSubdirectory("arkiv-bindings-").FullName;
        string store = Path.Combine(directory, "store"), file = Path.Combine(directory, "state");
        string imported = Path.Combine(directory, "imported"), refused = Path.Combine(directory, "refused"), stopped = Path.Combine(directory, "stopped");
        try
        {
            ArkivNative.Close(_handle);
            _handle = BitConverter.ToUInt64(ArkivNative.Open(Genesis, store));
            BlockResult last = ExecuteUntil(static r => r.Accounts.Count > 0, out RecordedBlock block);
            byte[] head = ArkivNative.Head(_handle), hash = head[8..40], root = head[40..72];
            ArkivNative.Close(_handle);

            long[] control = [0, 0];
            byte[] exported = ArkivNative.ExportState(store, file, control);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(exported.AsSpan(0, 40).ToArray(), Is.EqualTo((byte[])[.. head[..8], .. root]), "commit and state root");
                Assert.That((BitConverter.ToInt64(exported, 40), BitConverter.ToInt64(exported, 48)), Is.EqualTo((control[1], new FileInfo(file).Length)), "rows and bytes");
            }

            control[0] = 1;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(StatusOf(() => ArkivNative.ImportState(Genesis, file, refused, hash, hash, null)), Is.EqualTo(ArkivStatus.BadInput), "another state root");
                Assert.That(StatusOf(() => ArkivNative.ImportState(Genesis, file, stopped, hash, root, control)), Is.EqualTo(ArkivStatus.Cancelled));
                Assert.That(StatusOf(() => ArkivNative.Open(Genesis, refused)), Is.EqualTo(ArkivStatus.Internal), "what a refused import leaves");
                Assert.That(StatusOf(() => ArkivNative.Open(Genesis, stopped)), Is.EqualTo(ArkivStatus.Internal), "what a stopped import leaves");
            }

            byte[] result = ArkivNative.ImportState(Genesis, file, imported, hash, root, null);
            byte[][] accounts = [.. result.Skip(8).Chunk(20 + 32 + 8)];
            _handle = BitConverter.ToUInt64(ArkivNative.Open(Genesis, imported));
            ulong commit = Commit;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ArkivNative.Head(_handle), Is.EqualTo((byte[])[.. result[..8], .. hash, .. root, .. hash]));
                Assert.That(accounts.Select(a => ArkivNative.Account(_handle, commit, a.AsSpan(0, 20))), Is.EqualTo(accounts.Select(static a => (byte[])[1, .. a[20..]])), "the accounts listed");
                Assert.That(last.Accounts.Select(static a => (byte[])[.. a.Address, .. a.BalanceAndNonce]), Is.SubsetOf(accounts), "the accounts the last block wrote");
                Assert.That(Execute(Blocks[block.Number]).StateRoot, Is.EqualTo(Blocks[block.Number].StateRoot), "the next block");
            }
        }
        finally
        {
            ArkivNative.Close(_handle);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void Failures_carry_their_status()
    {
        byte[] otherRoot = [.. Blocks[0].Rlp];
        otherRoot.AsSpan(otherRoot.AsSpan().IndexOf(Convert.FromHexString(Blocks[0].StateRoot)), 32).Clear();
        ulong closed = BitConverter.ToUInt64(ArkivNative.Open(Genesis, null));
        ArkivNative.Close(closed);
        ArkivNative.Close(closed);

        ArkivNativeException mismatch = Assert.Throws<ArkivNativeException>(() => Execute(Blocks[0] with { Rlp = otherRoot }))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((mismatch.Status, mismatch.NativeMessage), Is.EqualTo((ArkivStatus.StateRootMismatch, $"0x{Blocks[0].StateRoot}")));
            Assert.That(StatusOf(() => Execute(Blocks[1])), Is.EqualTo(ArkivStatus.NotOnHead));
            Assert.That(StatusOf(() => ArkivNative.ExecuteBlock(_handle, [0xc0], [], ArkivApply.Commit)), Is.EqualTo(ArkivStatus.InvalidBlock));
            Assert.That(StatusOf(() => ArkivNative.ExecuteBlock(_handle, Blocks[0].Rlp, [0], ArkivApply.Commit)), Is.EqualTo(ArkivStatus.BadInput));
            Assert.That(StatusOf(() => ArkivNative.Head(closed)), Is.EqualTo(ArkivStatus.BadInput));
            Assert.That(StatusOf(() => ArkivNative.Open("{}", null)), Is.EqualTo(ArkivStatus.Internal));
        }
    }

    [TestCase(19)]
    [TestCase(33)]
    public void A_fixed_length_argument_of_another_length_is_refused(int length)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => ArkivNative.Account(_handle, 0, new byte[length]), Throws.InstanceOf<ArgumentException>());
            Assert.That(() => ArkivNative.Adopt(_handle, new byte[length]), Throws.InstanceOf<ArgumentException>());
            Assert.That(() => ArkivNative.BuildApply(0, [], new byte[length]), Throws.InstanceOf<ArgumentException>());
            Assert.That(() => ArkivNative.ImportState("", "file", "directory", new byte[length], new byte[32], null), Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => ArkivNative.ImportState("", "file", "directory", new byte[32], new byte[length], null), Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => ArkivNative.ImportState("", "file", "directory", new byte[32], new byte[32], new long[length]), Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => ArkivNative.ExportState("directory", "file", new long[length]), Throws.InstanceOf<ArgumentOutOfRangeException>());
        }
    }

    [Test]
    public void An_empty_path_is_refused()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => ArkivNative.Open(Genesis, ""), Throws.ArgumentException);
            Assert.That(() => ArkivNative.ExportState("", "file", null), Throws.ArgumentException);
            Assert.That(() => ArkivNative.ExportState("directory", "", null), Throws.ArgumentException);
            Assert.That(() => ArkivNative.ImportState(Genesis, "", "directory", new byte[32], new byte[32], null), Throws.ArgumentException);
            Assert.That(() => ArkivNative.ImportState(Genesis, "file", "", new byte[32], new byte[32], null), Throws.ArgumentException);
        }
    }

    [Test]
    public void A_library_of_another_version_is_refused()
    {
        const uint other = ArkivNative.AbiVersion + 1;
        Assert.That(ArkivNative.EnsureLoaded, Throws.Nothing);
        Assert.That(() => ArkivNative.RequireVersion(other), Throws.InstanceOf<BadImageFormatException>()
            .With.Message.Contains($"ABI version {other}").And.Message.Contains($"needs version {ArkivNative.AbiVersion}"));
    }

    [Test]
    public void An_assembly_in_a_load_context_of_its_own_can_close_its_store_as_it_unloads()
    {
        WeakReference context = OpenInContextOfItsOwn();
        for (int i = 0; context.IsAlive && i < 10; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.That(context.IsAlive, Is.False);
    }

    /// <summary>
    /// Opens a store through a second copy of the assembly, then adds a handler to its context's unloading, which is the first to
    /// call Close. No reference to the copy stays on the caller's stack.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OpenInContextOfItsOwn()
    {
        AssemblyLoadContext context = new("isolated", isCollectible: true);
        Type isolated = context.LoadFromAssemblyPath(typeof(ArkivNative).Assembly.Location).GetType(typeof(ArkivNative).FullName!)!;
        ulong handle = BitConverter.ToUInt64((byte[])isolated.GetMethod(nameof(ArkivNative.Open))!.Invoke(null, [Genesis, null])!);
        context.Unloading += _ => isolated.GetMethod(nameof(ArkivNative.Close))!.Invoke(null, [handle]);
        context.Unload();
        Assert.That(StatusOf(() => ArkivNative.Head(handle)), Is.EqualTo(ArkivStatus.BadInput), "both copies use one library, so the handle is closed here too");
        return new WeakReference(context);
    }

    private static ArkivStatus StatusOf(Action call) => Assert.Throws<ArkivNativeException>(call)!.Status;

    private BlockResult Execute(RecordedBlock block, ArkivApply apply = ArkivApply.Commit) =>
        BlockResult.Decode(ArkivNative.ExecuteBlock(_handle, block.Rlp, [.. block.Senders.SelectMany(static s => s)], apply));

    private BlockResult ExecuteUntil(Func<BlockResult, bool> found, out RecordedBlock block)
    {
        foreach (RecordedBlock next in Blocks)
        {
            block = next;
            BlockResult result = Execute(next);
            if (found(result)) return result;
        }
        throw new InvalidOperationException("no recorded block has such a result");
    }

    /// <summary>The status of an empty call under <paramref name="block"/>'s number.</summary>
    private string? Call(RecordedBlock block, byte[]? heldBlockHash)
    {
        const ulong gasLimit = 1_000_000;
        using JsonDocument result = JsonDocument.Parse(ArkivNative.Call(_handle, Commit, JsonSerializer.SerializeToUtf8Bytes(new
        {
            from = "0x" + new string('0', 40),
            to = "0x" + new string('1', 40),
            gas = gasLimit,
            blockNumber = block.Number,
            timestamp = 0,
            baseFee = 0,
            blockGasLimit = gasLimit,
            heldBlockHash = heldBlockHash is null ? null : "0x" + Convert.ToHexStringLower(heldBlockHash),
        })));
        return result.RootElement.GetProperty("status").GetString();
    }

    /// <summary>The hash of <paramref name="block"/>, the first field of its child's header.</summary>
    private static byte[] HashOf(RecordedBlock block) => Blocks[block.Number].Rlp[7..39];

    private static RecordedBlock[] LoadBlocks()
    {
        using GZipStream gzip = new(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "TestData", "rabdi-vectors-1-700.jsonl.gz")), CompressionMode.Decompress);
        using StreamReader reader = new(gzip);
        List<RecordedBlock> blocks = [];
        while (reader.ReadLine() is { } line)
        {
            using JsonDocument json = JsonDocument.Parse(line);
            JsonElement block = json.RootElement;
            blocks.Add(new RecordedBlock(
                block.GetProperty("number").GetUInt64(),
                Hex(block.GetProperty("rlp")),
                [.. block.GetProperty("senders").EnumerateArray().Select(Hex)],
                block.GetProperty("stateRoot").GetString()![2..],
                block.GetProperty("gasUsed").GetUInt64()));
        }
        return [.. blocks];

        static byte[] Hex(JsonElement value) => Convert.FromHexString(value.GetString()!.AsSpan(2));
    }

    private sealed record RecordedBlock(ulong Number, byte[] Rlp, byte[][] Senders, string StateRoot, ulong GasUsed);

    /// <summary>A block's result, decoded as <see cref="ArkivNative.ExecuteBlock"/> documents it.</summary>
    private sealed record BlockResult(string StateRoot, ulong GasUsed, List<(byte[] Address, byte[] BalanceAndNonce)> Accounts, List<(byte[] Key, string? Json)> Entities)
    {
        public static BlockResult Decode(byte[] encoded)
        {
            using BinaryReader reader = new(new MemoryStream(encoded));
            BlockResult result = new(Convert.ToHexStringLower(reader.ReadBytes(32)), reader.ReadUInt64(), [], []);
            reader.ReadByte();
            for (uint receipts = reader.ReadUInt32(); receipts > 0; receipts--)
            {
                reader.ReadBytes(1 + 8);
                for (uint logs = reader.ReadUInt32(); logs > 0; logs--)
                {
                    reader.ReadBytes(20);
                    reader.ReadBytes(32 * reader.ReadInt32());
                    reader.ReadBytes(reader.ReadInt32());
                }
            }
            for (uint accounts = reader.ReadUInt32(); accounts > 0; accounts--)
            {
                result.Accounts.Add((reader.ReadBytes(20), reader.ReadBytes(32 + 8)));
            }
            for (uint entities = reader.ReadUInt32(); entities > 0; entities--)
            {
                byte[] key = reader.ReadBytes(32);
                int length = reader.ReadInt32();
                result.Entities.Add((key, length < 0 ? null : System.Text.Encoding.UTF8.GetString(reader.ReadBytes(length))));
            }
            Assert.That(reader.BaseStream.Position, Is.EqualTo(encoded.Length), "the whole result is read");
            return result;
        }
    }
}
