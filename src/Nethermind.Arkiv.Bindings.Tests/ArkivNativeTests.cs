// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using NUnit.Framework;

namespace Nethermind.Arkiv.Native.Test;

/// <summary>The bindings over Rabdi's genesis and blocks 1-700: results equal to the headers, builds, calls, and the errors mapped.</summary>
[TestFixture]
public class ArkivNativeTests
{
    private const string GenesisHash = "a65a2b9e25129f0e8ccdf494dfd66ec744bdf400c806b832b1da86b0b939cbce";
    private const string GenesisRoot = "18f6f20576ca53378a20d9bf891eae550cdfdbc1473b05fe104e48f61720a9ec";

    private sealed record Vector(ulong Number, byte[] Rlp, byte[][] Senders, byte[] StateRoot, ulong GasUsed);

    internal static readonly string Genesis = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "rabdi-genesis.json"));
    private static readonly Lazy<Vector[]> Vectors = new(LoadVectors);

    private static Vector[] LoadVectors()
    {
        using GZipStream gzip = new(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "TestData", "rabdi-vectors-1-700.jsonl.gz")), CompressionMode.Decompress);
        using StreamReader reader = new(gzip);
        List<Vector> vectors = [];
        while (reader.ReadLine() is { } line)
        {
            using JsonDocument json = JsonDocument.Parse(line);
            JsonElement v = json.RootElement;
            vectors.Add(new Vector(
                v.GetProperty("number").GetUInt64(),
                Hex(v.GetProperty("rlp").GetString()!),
                [.. v.GetProperty("senders").EnumerateArray().Select(s => Hex(s.GetString()!))],
                Hex(v.GetProperty("stateRoot").GetString()!),
                v.GetProperty("gasUsed").GetUInt64()));
        }
        return [.. vectors];
    }

    private static byte[] Hex(string hex) => Convert.FromHexString(hex.StartsWith("0x", StringComparison.Ordinal) ? hex[2..] : hex);

    private static ulong OpenChain(string? directory, out byte[] opened)
    {
        opened = ArkivNative.Open(Genesis, directory);
        return BinaryPrimitives.ReadUInt64LittleEndian(opened);
    }

    private static byte[] Execute(ulong handle, Vector block, ArkivApply apply = ArkivApply.Commit) =>
        ArkivNative.ExecuteBlock(handle, block.Rlp, [.. block.Senders.SelectMany(s => s)], apply);

    [Test]
    public void Opens_at_rabdis_genesis()
    {
        ulong handle = OpenChain(null, out byte[] opened);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Convert.ToHexStringLower(opened.AsSpan(8, 32)), Is.EqualTo(GenesisRoot));
                Assert.That(Convert.ToHexStringLower(opened.AsSpan(40, 32)), Is.EqualTo(GenesisHash));
                Assert.That(Convert.ToHexStringLower(ArkivNative.Head(handle).AsSpan(8, 32)), Is.EqualTo(GenesisHash));
                Assert.That(ArkivNative.Head(handle), Has.Length.EqualTo(8 + 3 * 32), "commit, latest block, root, the head commit's block");
                Assert.That(Convert.ToHexStringLower(ArkivNative.Head(handle).AsSpan(72, 32)), Is.EqualTo(GenesisHash), "the head commit's block");
            }
        }
        finally
        {
            ArkivNative.Close(handle);
        }
    }

    [Test]
    public void Every_block_reaches_its_headers_state_root_and_gas()
    {
        ulong handle = OpenChain(null, out _);
        try
        {
            foreach (Vector block in Vectors.Value)
            {
                byte[] result = Execute(handle, block);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(result.AsSpan(0, 32).ToArray(), Is.EqualTo(block.StateRoot), $"block {block.Number}");
                    Assert.That(BinaryPrimitives.ReadUInt64LittleEndian(result.AsSpan(32)), Is.EqualTo(block.GasUsed), $"block {block.Number}");
                }
            }
            byte[] head = ArkivNative.Head(handle);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(head.AsSpan(40, 32).ToArray(), Is.EqualTo(Vectors.Value[^1].StateRoot));
                // Every Rabdi block runs a transaction and so changes state: the head commit is tagged with the latest.
                Assert.That(head.AsSpan(72, 32).ToArray(), Is.EqualTo(head.AsSpan(8, 32).ToArray()), "the head commit's block");
            }
        }
        finally
        {
            ArkivNative.Close(handle);
        }
    }

    [Test]
    public void A_held_block_commits_when_adopted()
    {
        ulong handle = OpenChain(null, out _);
        ulong reference = OpenChain(null, out _);
        try
        {
            Vector first = Vectors.Value[0];
            byte[] committed = Execute(reference, first);
            byte[] hash = ArkivNative.Head(reference).AsSpan(8, 32).ToArray();

            byte[] held = Execute(handle, first, ArkivApply.Hold);
            Assert.That(Convert.ToHexStringLower(ArkivNative.Head(handle).AsSpan(8, 32)), Is.EqualTo(GenesisHash), "nothing commits while held");
            ArkivNative.Adopt(handle, hash);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(held, Is.EqualTo(committed), "a held block reports what a committed one does");
                Assert.That(ArkivNative.Head(handle), Is.EqualTo(ArkivNative.Head(reference)));
                Assert.That(Assert.Throws<ArkivNativeException>(() => ArkivNative.Adopt(handle, hash))!.Status, Is.EqualTo(ArkivStatus.NotOnHead), "adopted already");
                Assert.That(() => ArkivNative.Adopt(handle, new byte[31]), Throws.ArgumentException);
            }
        }
        finally
        {
            ArkivNative.Close(handle);
            ArkivNative.Close(reference);
        }
    }

    [Test]
    public void Errors_carry_their_status()
    {
        ulong handle = OpenChain(null, out _);
        try
        {
            ArkivNativeException offHead = Assert.Throws<ArkivNativeException>(() => Execute(handle, Vectors.Value[1]))!;
            ArkivNativeException garbage = Assert.Throws<ArkivNativeException>(() => ArkivNative.ExecuteBlock(handle, [1, 2, 3], [], ArkivApply.Commit))!;
            ArkivNativeException emptyList = Assert.Throws<ArkivNativeException>(() => ArkivNative.ExecuteBlock(handle, [0xc0], [], ArkivApply.DryRun))!;
            ArkivNativeException senders = Assert.Throws<ArkivNativeException>(() => ArkivNative.ExecuteBlock(handle, [0xc0], [0], ArkivApply.DryRun))!;
            ArkivNativeException apply = Assert.Throws<ArkivNativeException>(() => ArkivNative.ExecuteBlock(handle, [0xc0], [], (ArkivApply)3))!;
            ArkivNativeException noChain = Assert.Throws<ArkivNativeException>(() => ArkivNative.ExecuteBlock(0, [0xc0], [], ArkivApply.DryRun))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(offHead.Status, Is.EqualTo(ArkivStatus.NotOnHead));
                Assert.That(garbage.Status, Is.EqualTo(ArkivStatus.InvalidBlock), "a block that does not decode is invalid");
                Assert.That(emptyList.Status, Is.EqualTo(ArkivStatus.InvalidBlock), "a block that does not decode is invalid");
                Assert.That(senders.Status, Is.EqualTo(ArkivStatus.BadInput), "senders are 20 bytes each");
                Assert.That(apply.Status, Is.EqualTo(ArkivStatus.BadInput), "the apply mode is 0, 1 or 2");
                Assert.That(noChain.Status, Is.EqualTo(ArkivStatus.BadInput), "no chain has handle 0");
            }
        }
        finally
        {
            ArkivNative.Close(handle);
        }
    }

    [Test]
    public void A_closed_handle_is_refused_and_closing_twice_is_harmless()
    {
        ulong handle = OpenChain(null, out _);
        ArkivNative.Close(handle);
        ArkivNative.Close(handle);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Assert.Throws<ArkivNativeException>(() => ArkivNative.Head(handle))!.Status, Is.EqualTo(ArkivStatus.BadInput));
            Assert.That(Assert.Throws<ArkivNativeException>(() => ArkivNative.Head(0))!.Status, Is.EqualTo(ArkivStatus.BadInput));
            Assert.That(Assert.Throws<ArkivNativeException>(() => ArkivNative.BuildFinish(12345))!.Status, Is.EqualTo(ArkivStatus.BadInput));
        }
    }

    [TestCase(0)]
    [TestCase(19)]
    [TestCase(21)]
    public void An_address_of_another_length_is_refused_before_the_native_call(int length)
    {
        ulong handle = OpenChain(null, out _);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => ArkivNative.Account(handle, new byte[length]), Throws.ArgumentException);
                Assert.That(() => ArkivNative.BuildApply(0, [], new byte[length]), Throws.ArgumentException);
            }
        }
        finally
        {
            ArkivNative.Close(handle);
        }
    }

    [Test]
    public void A_store_lists_its_accounts_and_reads_them_back()
    {
        string directory = Path.Combine(Path.GetTempPath(), "arkiv-bindings-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Block 409 carries Rabdi's first plain transfer.
            Vector transfer = Vectors.Value[408];
            ulong handle = OpenChain(directory, out _);
            foreach (Vector block in Vectors.Value.Take(409)) Execute(handle, block);
            ArkivNative.Close(handle);

            byte[] listed = ArkivNative.StoreAccounts(directory);
            byte[] sender = transfer.Senders[1];
            handle = OpenChain(directory, out _);
            try
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(listed.Chunk(20).Any(a => a.SequenceEqual(sender)), Is.True, "the transfer's sender is listed");
                    Assert.That(ArkivNative.Account(handle, sender)[0], Is.EqualTo(1), "and holds an account");
                }
            }
            finally
            {
                ArkivNative.Close(handle);
            }
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// A build asked for its accounts reports, for each of the first Rabdi blocks with a user transaction, exactly the
    /// accounts and values executing that block reports, and reaches its root; a build not asked reports none.
    /// </summary>
    [Test]
    public void A_build_asked_for_its_accounts_reports_what_its_execution_reports()
    {
        ulong handle = OpenChain(null, out _);
        try
        {
            int checkedBlocks = 0;
            foreach (Vector block in Vectors.Value)
            {
                if (block.Senders.Length > 1)
                {
                    byte[] reported = Build(handle, block, reportAccounts: true);
                    byte[] unreported = Build(handle, block, reportAccounts: false);
                    byte[] executed = Execute(handle, block);
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(reported.AsSpan(0, 32).ToArray(), Is.EqualTo(block.StateRoot), $"root of block {block.Number}");
                        Assert.That(AccountCount(executed), Is.Positive, $"block {block.Number} wrote accounts");
                        Assert.That(Accounts(reported), Is.EqualTo(Accounts(executed)), $"accounts of block {block.Number}");
                        Assert.That(AccountCount(unreported), Is.Zero, $"block {block.Number}: a build not asked reports no account");
                    }
                    if (++checkedBlocks == 3) return;
                    continue;
                }
                Execute(handle, block);
            }
            Assert.Fail($"{checkedBlocks} blocks with user transactions");
        }
        finally
        {
            ArkivNative.Close(handle);
        }
    }

    /// <summary>
    /// A call naming a held block is accepted while that block is held over the head, leaves the head where it was, and
    /// is refused once the block is adopted.
    /// </summary>
    [Test]
    public void A_call_accepts_only_the_live_held_block()
    {
        ulong handle = OpenChain(null, out _);
        ulong reference = OpenChain(null, out _);
        try
        {
            Vector target = Vectors.Value[0];
            Execute(reference, target);
            byte[] hash = ArkivNative.Head(reference).AsSpan(8, 32).ToArray();
            byte[] parent = ArkivNative.Head(handle);
            Execute(handle, target, ArkivApply.Hold);
            byte[] request = HeldCall(target, hash);

            using JsonDocument result = JsonDocument.Parse(ArkivNative.Call(handle, request));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.RootElement.GetProperty("status").GetString(), Is.EqualTo("success"), "a live held child is a valid call target");
                Assert.That(ArkivNative.Head(handle), Is.EqualTo(parent), "the call does not move the head");
            }

            ArkivNative.Adopt(handle, hash);
            Assert.That(Assert.Throws<ArkivNativeException>(() => ArkivNative.Call(handle, request))!.Status, Is.EqualTo(ArkivStatus.NotOnHead), "an adopted block is no longer held");
        }
        finally
        {
            ArkivNative.Close(handle);
            ArkivNative.Close(reference);
        }
    }

    /// <summary>Builds <paramref name="block"/> on the head from its header and transactions, as a block producer would.</summary>
    private static byte[] Build(ulong handle, Vector block, bool reportAccounts)
    {
        IReadOnlyList<byte[]> parts = Rlp.Items(block.Rlp);
        IReadOnlyList<byte[]> transactions = Rlp.Items(parts[1]);
        ulong session = ArkivNative.BuildBegin(handle, parts[0]);
        try
        {
            if (reportAccounts) ArkivNative.BuildReportAccounts(session);
            for (int i = 0; i < transactions.Count; i++)
            {
                ArkivNative.BuildApply(session, Rlp.Transaction(transactions[i]), block.Senders[i]);
            }
        }
        catch
        {
            ArkivNative.BuildAbort(session);
            throw;
        }
        return ArkivNative.BuildFinish(session);
    }

    /// <summary>A call at <paramref name="block"/>, held as <paramref name="heldHash"/>, under the block's own fields.</summary>
    private static byte[] HeldCall(Vector block, byte[] heldHash)
    {
        IReadOnlyList<byte[]> header = Rlp.Items(Rlp.Items(block.Rlp)[0]);
        ulong gasLimit = Rlp.UInt(header[9]);
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            from = "0x" + new string('0', 40),
            to = "0x" + new string('1', 40),
            gas = gasLimit,
            blockNumber = Rlp.UInt(header[8]),
            timestamp = Rlp.UInt(header[11]),
            baseFee = header.Count > 15 ? Rlp.UInt(header[15]) : 0,
            blockGasLimit = gasLimit,
            beneficiary = "0x" + Convert.ToHexStringLower(Rlp.Payload(header[2])),
            heldBlockHash = "0x" + Convert.ToHexStringLower(heldHash),
        });
    }

    /// <summary>The offset of a block result's account count: past its root, gas, requests flag and receipts.</summary>
    private static int AccountsOffset(ReadOnlySpan<byte> result)
    {
        int at = 32 + 8 + 1;
        uint receipts = U32(result, ref at);
        for (uint r = 0; r < receipts; r++)
        {
            at += 1 + 8;
            uint logs = U32(result, ref at);
            for (uint l = 0; l < logs; l++)
            {
                at += 20;
                at += 32 * (int)U32(result, ref at);
                at += (int)U32(result, ref at);
            }
        }
        return at;

        static uint U32(ReadOnlySpan<byte> bytes, ref int at)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);
            at += 4;
            return value;
        }
    }

    private static uint AccountCount(byte[] result) => BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(AccountsOffset(result)));

    /// <summary>A block result's accounts: their count, then 20 bytes of address, 32 of balance and 8 of nonce each.</summary>
    private static byte[] Accounts(byte[] result)
    {
        int at = AccountsOffset(result);
        return result.AsSpan(at, 4 + 60 * (int)AccountCount(result)).ToArray();
    }
}
