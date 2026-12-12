// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

module Fuaran.Survey.Sav.Tests.IntegrityTests

open System
open System.Buffers.Binary
open System.IO
open System.IO.Compression
open System.Text
open Expecto
open Fuaran.Survey.Sav

let private writeI32 (ms: MemoryStream) (v: int) =
    let b = Array.zeroCreate<byte> 4
    BinaryPrimitives.WriteInt32LittleEndian(Span b, v)
    ms.Write(b, 0, 4)

let private writeI64 (ms: MemoryStream) (v: int64) =
    let b = Array.zeroCreate<byte> 8
    BinaryPrimitives.WriteInt64LittleEndian(Span b, v)
    ms.Write(b, 0, 8)

let private writeHeader (ms: MemoryStream) (magic: string) (compression: int) (nCases: int) =
    let h = Array.zeroCreate<byte> 176
    Encoding.ASCII.GetBytes(magic, 0, 4, h, 0) |> ignore
    BinaryPrimitives.WriteInt32LittleEndian(Span(h, 64, 4), 2)
    BinaryPrimitives.WriteInt32LittleEndian(Span(h, 72, 4), compression)
    BinaryPrimitives.WriteInt32LittleEndian(Span(h, 76, 4), 0)
    BinaryPrimitives.WriteInt32LittleEndian(Span(h, 80, 4), nCases)
    BinaryPrimitives.WriteDoubleLittleEndian(Span(h, 84, 8), 100.0)
    ms.Write(h, 0, h.Length)

let private writeVar (ms: MemoryStream) (typ: int) (hasLabel: int) (nMissing: int) (name: string) =
    writeI32 ms 2
    writeI32 ms typ
    writeI32 ms hasLabel
    writeI32 ms nMissing
    writeI32 ms 0
    writeI32 ms 0
    let nb = Array.create 8 32uy
    let raw = Encoding.ASCII.GetBytes name
    Array.blit raw 0 nb 0 (min 8 raw.Length)
    ms.Write(nb, 0, 8)

let private zlibCompress (payload: byte[]) =
    use ms = new MemoryStream()

    (use z = new ZLibStream(ms, CompressionMode.Compress, true)
     z.Write(payload, 0, payload.Length))

    ms.ToArray()

let private writeTempFile (name: string) (bytes: byte[]) =
    let dir = Fixtures.tempDir ()
    let p = Path.Combine(dir, name)
    File.WriteAllBytes(p, bytes)
    p

let private writeMinimalStore () =
    let dir = Fixtures.tempDir ()
    use file = Fixtures.openFixture "plain-le.sav"
    Columnar.write file dir |> ignore
    dir

let tests =
    testList
        "integrity"
        [ test "the fingerprint is stable across two reads of one file" {
              use a = Fixtures.openFixture "plain-le.sav"
              use b = Fixtures.openFixture "plain-le.sav"
              Expect.equal a.Dictionary.Fingerprint b.Dictionary.Fingerprint "same bytes, same fingerprint"
              Expect.equal a.Dictionary.Fingerprint.Length 64 "SHA-256 as lower-case hex"
              Expect.equal (a.Dictionary.Fingerprint.ToLowerInvariant()) a.Dictionary.Fingerprint "lower-case"
          }

          test "the fingerprint differs between the little- and big-endian fixtures" {
              use le = Fixtures.openFixture "plain-le.sav"
              use be = Fixtures.openFixture "plain-be.sav"
              Expect.notEqual le.Dictionary.Fingerprint be.Dictionary.Fingerprint "different dictionary bytes"
          }

          test "every fixture scans to four cases, Complete" {
              for name in Fixtures.names do
                  use file = Fixtures.openFixture name
                  let _, count, ending = Fixtures.readAll file
                  Expect.equal (count, ending) (4, Complete) name
          }

          test "a file cut short part-way through a case reports Truncated" {
              let bytes = File.ReadAllBytes(Fixtures.path "plain-le.sav")
              let dir = Fixtures.tempDir ()
              let cut = Path.Combine(dir, "truncated.sav")
              File.WriteAllBytes(cut, bytes[0 .. bytes.Length - 101])
              use file = SavFile.openFile cut None
              let _, count, ending = Fixtures.readAll file
              Expect.equal ending Truncated "ending"
              Expect.equal count 3 "the three whole cases were delivered"
          }

          test "a file whose header promises more cases than it holds reports ShortOfHeader" {
              let bytes = File.ReadAllBytes(Fixtures.path "plain-le.sav")
              use probe = Fixtures.openFixture "plain-le.sav"

              let caseBytes =
                  (probe.Raw.Variables
                   |> List.sumBy (fun v -> if v.Width = 0 then 1 else (v.Width + 7) / 8))
                  * 8

              let dir = Fixtures.tempDir ()
              let cut = Path.Combine(dir, "short.sav")
              File.WriteAllBytes(cut, bytes[0 .. bytes.Length - caseBytes - 1])
              use file = SavFile.openFile cut None
              let _, count, ending = Fixtures.readAll file
              Expect.equal (count, ending) (3, ShortOfHeader) "one whole case missing"
          }

          test "a file that is not an SPSS system file is refused on open" {
              let dir = Fixtures.tempDir ()
              let bad = Path.Combine(dir, "not-spss.sav")
              File.WriteAllText(bad, String.replicate 20 "not an SPSS file ")
              Expect.throws (fun () -> (SavFile.openFile bad None :> System.IDisposable).Dispose()) "magic check"
              let tiny = Path.Combine(dir, "tiny.sav")
              File.WriteAllBytes(tiny, Encoding.ASCII.GetBytes "$FL2")
              Expect.throws (fun () -> (SavFile.openFile tiny None :> System.IDisposable).Dispose()) "too short"
          }

          test "an unknown encoding override is refused" {
              Expect.throws
                  (fun () ->
                      (SavFile.openFile (Fixtures.path "plain-le.sav") (Some "no-such-encoding") :> System.IDisposable)
                          .Dispose())
                  "unknown encoding"
          }

          test "manifest.json ../ path traversal in DataFile, ValidityFile, or DictionaryFile is refused" {
              for target in [ "\"col-00000.bin\""; "\"col-00000.valid\""; "\"col-00003.dict\"" ] do
                  let dir = writeMinimalStore ()
                  let manifestPath = Path.Combine(dir, "manifest.json")
                  let text = File.ReadAllText manifestPath
                  let tampered = text.Replace(target, "\"../outside.bin\"")
                  File.WriteAllText(manifestPath, tampered)

                  Expect.throwsT<InvalidDataException>
                      (fun () -> (Columnar.openStore dir :> IDisposable).Dispose())
                      (sprintf "relative traversal on %s must fail closed" target)
          }

          test "manifest.json rooted path traversal is refused" {
              let dir = writeMinimalStore ()
              let manifestPath = Path.Combine(dir, "manifest.json")
              let rooted = Path.Combine(Path.GetTempPath(), "outside.bin").Replace("\\", "\\\\")
              let text = File.ReadAllText manifestPath
              let tampered = text.Replace("\"col-00000.bin\"", sprintf "\"%s\"" rooted)
              File.WriteAllText(manifestPath, tampered)

              Expect.throwsT<InvalidDataException>
                  (fun () -> (Columnar.openStore dir :> IDisposable).Dispose())
                  "rooted path must fail closed"
          }

          test "manifest.json rejects unsupported version, negative cases, and duplicate column names" {
              let dirVer = writeMinimalStore ()
              let mpVer = Path.Combine(dirVer, "manifest.json")
              File.WriteAllText(mpVer, (File.ReadAllText mpVer).Replace("\"version\": 1", "\"version\": 99"))

              Expect.throwsT<InvalidDataException>
                  (fun () -> (Columnar.openStore dirVer :> IDisposable).Dispose())
                  "unsupported version"

              let dirCases = writeMinimalStore ()
              let mpCases = Path.Combine(dirCases, "manifest.json")
              File.WriteAllText(mpCases, (File.ReadAllText mpCases).Replace("\"cases\": 4", "\"cases\": -1"))

              Expect.throwsT<InvalidDataException>
                  (fun () -> (Columnar.openStore dirCases :> IDisposable).Dispose())
                  "negative cases"

              let dirDup = writeMinimalStore ()
              let mpDup = Path.Combine(dirDup, "manifest.json")
              File.WriteAllText(mpDup, (File.ReadAllText mpDup).Replace("\"name\": \"gender\"", "\"name\": \"ID\""))

              Expect.throwsT<InvalidDataException>
                  (fun () -> (Columnar.openStore dirDup :> IDisposable).Dispose())
                  "duplicate case-insensitive column name"
          }

          test "corrupt .dict offsets are refused when opening a string column" {
              let dir = writeMinimalStore ()
              let dictPath = Path.Combine(dir, "col-00003.dict")
              use ms = new MemoryStream()
              writeI32 ms 2
              writeI32 ms 0
              writeI32 ms 100
              writeI32 ms 50
              ms.Write([| 65uy; 66uy; 67uy; 68uy |], 0, 4)
              File.WriteAllBytes(dictPath, ms.ToArray())
              use store = Columnar.openStore dir

              Expect.throwsT<InvalidDataException>
                  (fun () -> store.Column "city" |> ignore)
                  "non-monotonic or out-of-range .dict offsets"
          }

          test "a 2 GB file-controlled length before EOF fails closed without allocating" {
              use ms = new MemoryStream()
              writeHeader ms "$FL2" 0 0
              writeVar ms 0 1 0 "V1"
              writeI32 ms 2_000_000_000
              let path = writeTempFile "huge-len.sav" (ms.ToArray())

              Expect.throwsT<InvalidDataException>
                  (fun () -> (SavFile.openFile path None :> IDisposable).Dispose())
                  "huge length before EOF"
          }

          test "type-7 extension size * count 32-bit overflow is refused" {
              use ms = new MemoryStream()
              writeHeader ms "$FL2" 0 0
              writeI32 ms 7
              writeI32 ms 99
              writeI32 ms 65536
              writeI32 ms 65536
              writeI32 ms 999
              writeI32 ms 0
              let path = writeTempFile "ext-overflow.sav" (ms.ToArray())

              Expect.throwsT<InvalidDataException>
                  (fun () -> (SavFile.openFile path None :> IDisposable).Dispose())
                  "size * count overflow"
          }

          test "very-long-string w + 251 32-bit overflow is refused" {
              use ms = new MemoryStream()
              writeHeader ms "$FL2" 0 0
              writeVar ms 255 0 0 "V1"
              let payload = Encoding.ASCII.GetBytes "V1=2147483647"
              writeI32 ms 7
              writeI32 ms 14
              writeI32 ms 1
              writeI32 ms payload.Length
              ms.Write(payload, 0, payload.Length)
              writeI32 ms 999
              writeI32 ms 0
              let path = writeTempFile "vls-overflow.sav" (ms.ToArray())

              Expect.throwsT<InvalidDataException>
                  (fun () -> (SavFile.openFile path None :> IDisposable).Dispose())
                  "w + 251 overflow"
          }

          test "nMissing = Int32.MinValue and typ < -1 are refused" {
              use ms1 = new MemoryStream()
              writeHeader ms1 "$FL2" 0 0
              writeVar ms1 0 0 Int32.MinValue "V1"
              writeI32 ms1 999
              writeI32 ms1 0
              let path1 = writeTempFile "nmissing-min.sav" (ms1.ToArray())

              Expect.throwsT<InvalidDataException>
                  (fun () -> (SavFile.openFile path1 None :> IDisposable).Dispose())
                  "nMissing = Int32.MinValue"

              use ms2 = new MemoryStream()
              writeHeader ms2 "$FL2" 0 0
              writeVar ms2 -2 0 0 "V1"
              writeI32 ms2 999
              writeI32 ms2 0
              let path2 = writeTempFile "typ-neg2.sav" (ms2.ToArray())

              Expect.throwsT<InvalidDataException>
                  (fun () -> (SavFile.openFile path2 None :> IDisposable).Dispose())
                  "typ < -1"
          }

          test "thousands of empty .zsav blocks read iteratively without stack overflow" {
              use ms = new MemoryStream()
              writeHeader ms "$FL3" 2 0
              writeVar ms 0 0 0 "V1"
              writeI32 ms 999
              writeI32 ms 0
              let zheaderOfs = ms.Position
              // Placeholder for zheader (24 bytes)
              writeI64 ms zheaderOfs
              writeI64 ms 0L
              writeI64 ms 0L
              let emptyBlockOfs = ms.Position
              let emptyZlib = zlibCompress [||]
              ms.Write(emptyZlib, 0, emptyZlib.Length)
              let endBlockOfs = ms.Position
              let endZlib = zlibCompress [| 252uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
              ms.Write(endZlib, 0, endZlib.Length)
              let ztrailerOfs = ms.Position
              let emptyBlocks = 20_000
              writeI64 ms -100L
              writeI64 ms 0L
              writeI32 ms 0x3ff000
              writeI32 ms (emptyBlocks + 1)

              for _ in 1..emptyBlocks do
                  writeI64 ms 0L
                  writeI64 ms emptyBlockOfs
                  writeI32 ms 0
                  writeI32 ms emptyZlib.Length

              writeI64 ms 0L
              writeI64 ms endBlockOfs
              writeI32 ms 8
              writeI32 ms endZlib.Length
              let ztrailerLen = ms.Position - ztrailerOfs
              ms.Position <- zheaderOfs + 8L
              writeI64 ms ztrailerOfs
              writeI64 ms ztrailerLen
              let path = writeTempFile "many-empty-blocks.zsav" (ms.ToArray())
              use file = SavFile.openFile path None
              let _, count, ending = Fixtures.readAll file
              Expect.equal (count, ending) (0, Complete) "iterative read over 20k empty blocks"
          }

          test "a .zsav zlib decompression bomb exceeding declared uncompressedSize is refused" {
              use ms = new MemoryStream()
              writeHeader ms "$FL3" 2 1
              writeVar ms 0 0 0 "V1"
              writeI32 ms 999
              writeI32 ms 0
              let zheaderOfs = ms.Position
              writeI64 ms zheaderOfs
              writeI64 ms 0L
              writeI64 ms 0L
              let bombBlockOfs = ms.Position
              let bombPayload = Array.zeroCreate<byte> (128 * 1024)
              let bombZlib = zlibCompress bombPayload
              ms.Write(bombZlib, 0, bombZlib.Length)
              let ztrailerOfs = ms.Position
              writeI64 ms -100L
              writeI64 ms 0L
              writeI32 ms 64
              writeI32 ms 1
              writeI64 ms 0L
              writeI64 ms bombBlockOfs
              writeI32 ms 64 // declared 64 bytes, actually decompresses to 128 KiB
              writeI32 ms bombZlib.Length
              let ztrailerLen = ms.Position - ztrailerOfs
              ms.Position <- zheaderOfs + 8L
              writeI64 ms ztrailerOfs
              writeI64 ms ztrailerLen
              let path = writeTempFile "zlib-bomb.zsav" (ms.ToArray())
              use file = SavFile.openFile path None

              Expect.throwsT<InvalidDataException>
                  (fun () -> Fixtures.readAll file |> ignore)
                  "decompression bomb exceeding declared uncompressedSize"
          }

          test "unbounded 0uy padding spins in bytecodeUnits are refused" {
              use ms = new MemoryStream(Array.zeroCreate<byte> (1_048_576 + 16))
              let next = Binary.bytecodeUnits ms 100.0

              Expect.throwsT<InvalidDataException> (fun () -> next () |> ignore) "consecutive 0uy padding spin cap"
          } ]
