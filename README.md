# Arkiv bindings

[![Test](https://github.com/nethermindeth/arkiv-bindings/actions/workflows/test-publish.yml/badge.svg)](https://github.com/nethermindeth/arkiv-bindings/actions/workflows/test-publish.yml)
[![Nethermind.Arkiv.Bindings](https://img.shields.io/nuget/v/Nethermind.Arkiv.Bindings)](https://www.nuget.org/packages/Nethermind.Arkiv.Bindings)

C# bindings for [Arkiv](https://github.com/Arkiv-Network/arkiv)'s block executor and its
[GolemDB](https://github.com/Arkiv-Network/golemdb) store, used by Nethermind's Arkiv plugin. The library they load,
`native/arkiv-ffi`, is a C interface over the crates of Arkiv v1.0.0.

```csharp
using System.Buffers.Binary;
using System.Numerics;
using Nethermind.Arkiv.Native;

byte[] block = File.ReadAllBytes("block.rlp");
byte[] senders = File.ReadAllBytes("senders"); // 20 bytes each
byte[] address = Convert.FromHexString(args[0]);

ulong chain = BinaryPrimitives.ReadUInt64LittleEndian(ArkivNative.Open(File.ReadAllText("genesis.json"), "store"));
try
{
    byte[] result = ArkivNative.ExecuteBlock(chain, block, senders, ArkivApply.Commit);
    Console.WriteLine($"State root: {Convert.ToHexString(result.AsSpan(0, 32))}");

    ulong commit = BinaryPrimitives.ReadUInt64LittleEndian(ArkivNative.Head(chain));
    byte[] account = ArkivNative.Account(chain, commit, address);
    Console.WriteLine($"Balance: {new BigInteger(account.AsSpan(1, 32), isUnsigned: true, isBigEndian: true)}");
}
finally
{
    ArkivNative.Close(chain);
}
```

Each member's documentation gives the layout of the bytes it returns.

## Platforms

linux-x64 and linux-arm64 with glibc 2.35 or later, osx-arm64 and osx-x64 with macOS 15 or later. Arkiv's reth fork does
not build on Windows.

An application published for one platform has the library beside it, others in `runtimes/<rid>/native`: replace that file
to run another build. A single file with the library inside must be published again.

## Build and test

This needs the .NET 10 SDK, rustup and libclang.

```sh
(cd native/arkiv-ffi && cargo test --release && cargo build --release)
mkdir -p src/Nethermind.Arkiv.Bindings/runtimes/linux-x64/native
cp native/arkiv-ffi/target/release/libarkiv_ffi.so src/Nethermind.Arkiv.Bindings/runtimes/linux-x64/native/
(cd src/Nethermind.Arkiv.Bindings.Tests && dotnet test -c release)
```

## Release

To set up once: Git LFS and pull requests by GitHub Actions in the repository, its environments `nuget-staging` and
`nuget-production` with the secret `NUGET_USER` (the nuget.org user who publishes), and for each of them a
trusted-publishing policy for `test-publish.yml` on int.nugettest.org or nuget.org.

1. Set the version in `src/Directory.Build.props`. For another Arkiv release, change the tags in
   `native/arkiv-ffi/Cargo.toml` and generate the notices again.
2. Run **Build libarkiv_ffi** with *Create a pull request*. Close and reopen the one it opens, to start its checks, and
   merge it.
3. Run **Test / Publish** on `main` with *Staging*, then on the same commit with *Production*. It tests the committed
   libraries on their platforms and refuses ones built from other source. If `main` moved after *Staging*, start again
   there, with a new version if the feed has the old one. If a push ends without an answer, rerun the failed job unless
   the version from this commit is on the feed.

## License

The license is [MIT](https://github.com/nethermindeth/arkiv-bindings/blob/main/LICENSE).

The libraries in the package link Arkiv, its reth fork and their dependencies, whose licenses are in
[THIRD-PARTY-NOTICES](https://github.com/nethermindeth/arkiv-bindings/blob/main/THIRD-PARTY-NOTICES).
`cargo about generate about.hbs -o ../../THIRD-PARTY-NOTICES` in `native/arkiv-ffi` generates it.
