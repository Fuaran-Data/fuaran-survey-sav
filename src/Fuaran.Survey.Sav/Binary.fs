// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Survey.Sav

open System
open System.IO
open System.IO.Compression

// ============================================================================
//  Binary input: fixed-size reads in the file's byte order, and the case data
//  as a stream of 8-byte units under each of the three compression modes.
// ============================================================================

module internal BinaryLimits =
    /// Maximum byte size for a single dictionary record, string field, or .zsav block (64 MiB).
    [<Literal>]
    let maxBlockBytes = 67_108_864

    /// Maximum consecutive 0uy padding bytes allowed in a bytecode stream before failing closed.
    [<Literal>]
    let maxPaddingRun = 1_048_576

/// Fixed-size reads in the file's byte order (`swap` = the file's order differs from the host's).
type Src(s: Stream, swap: bool) =
    member _.Stream = s
    member _.Swap = swap

    member internal _.Remaining =
        if s.CanSeek then
            max 0L (s.Length - s.Position)
        else
            Int64.MaxValue

    member this.Bytes(n: int) =
        if n < 0 then
            raise (InvalidDataException(sprintf "Negative byte length %d." n))

        if n > BinaryLimits.maxBlockBytes then
            raise (
                InvalidDataException(sprintf "Declared byte length %d exceeds limit %d." n BinaryLimits.maxBlockBytes)
            )

        if s.CanSeek && int64 n > this.Remaining then
            raise (
                InvalidDataException(
                    sprintf "Declared byte length %d exceeds remaining stream bytes %d." n this.Remaining
                )
            )

        let b = Array.zeroCreate<byte> n
        s.ReadExactly(b, 0, n)
        b

    member private _.Fix(b: byte[]) =
        if swap then
            Array.Reverse b

        b

    member this.Int32() =
        BitConverter.ToInt32(this.Fix(this.Bytes 4), 0)

    member this.Int64() =
        BitConverter.ToInt64(this.Fix(this.Bytes 8), 0)

    member this.Double() =
        BitConverter.ToDouble(this.Fix(this.Bytes 8), 0)

    member _.AtEnd = s.Position >= s.Length

/// A read-only stream over a sequence of streams opened one after another (the .zsav blocks).
type ConcatStream(parts: seq<unit -> Stream>) =
    inherit Stream()
    let e = parts.GetEnumerator()
    let mutable cur: Stream = null
    let mutable disposed = false
    override _.CanRead = true
    override _.CanSeek = false
    override _.CanWrite = false
    override _.Length = raise (NotSupportedException())

    override _.Position
        with get () = raise (NotSupportedException())
        and set _ = raise (NotSupportedException())

    override _.Flush() = ()
    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength _ = raise (NotSupportedException())
    override _.Write(_, _, _) = raise (NotSupportedException())

    override _.Read(buffer: byte[], offset: int, count: int) =
        let mutable result = 0
        let mutable done' = count = 0

        while not done' do
            if isNull cur then
                if e.MoveNext() then cur <- e.Current() else done' <- true
            else
                let n = cur.Read(buffer, offset, count)

                if n > 0 then
                    result <- n
                    done' <- true
                else
                    cur.Dispose()
                    cur <- null

        result

    override _.Dispose(disposing: bool) =
        if disposing && not disposed then
            disposed <- true

            if not (isNull cur) then
                cur.Dispose()
                cur <- null

            e.Dispose()

        base.Dispose disposing

/// A read-only wrapper that enforces a hard uncompressed byte cap on a decompressed block.
type private BoundedDecompressStream(inner: Stream, maxBytes: int64) =
    inherit Stream()
    let mutable totalRead = 0L
    let probe = Array.zeroCreate<byte> 1
    override _.CanRead = true
    override _.CanSeek = false
    override _.CanWrite = false
    override _.Length = raise (NotSupportedException())

    override _.Position
        with get () = raise (NotSupportedException())
        and set _ = raise (NotSupportedException())

    override _.Flush() = ()
    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength _ = raise (NotSupportedException())
    override _.Write(_, _, _) = raise (NotSupportedException())

    override _.Read(buffer: byte[], offset: int, count: int) =
        if count = 0 then
            0
        else
            let rem = maxBytes - totalRead

            if rem <= 0L then
                if inner.Read(probe, 0, 1) > 0 then
                    raise (
                        InvalidDataException(
                            sprintf "Decompressed block exceeds declared uncompressed size %d." maxBytes
                        )
                    )

                0
            else
                let toRead = int (min (int64 count) rem)
                let n = inner.Read(buffer, offset, toRead)
                totalRead <- totalRead + int64 n
                n

    override _.Dispose(disposing: bool) =
        if disposing then
            inner.Dispose()

        base.Dispose disposing

/// One 8-byte unit of case data.
[<Struct>]
type DataUnit =
    | UBytes of bytes: byte[] // 8 raw bytes: a double, or 8 characters of a string
    | UNum of num: float // bytecode-compressed small integer
    | USpaces // bytecode 254: eight spaces
    | USysMis // bytecode 255: system-missing
    | UEnd

module Binary =

    /// Reads until `buf` is full or the stream ends; returns the number of bytes read.
    let readUpTo (s: Stream) (buf: byte[]) =
        let mutable total = 0
        let mutable go = true

        while go && total < buf.Length do
            let n = s.Read(buf, total, buf.Length - total)

            if n = 0 then go <- false else total <- total + n

        total

    /// An 8-byte unit as a double in the file's byte order.
    let toDoubleWith (swap: bool) (b: byte[]) =
        if swap then
            let c = Array.copy b
            Array.Reverse c
            BitConverter.ToDouble(c, 0)
        else
            BitConverter.ToDouble(b, 0)

    /// Compression 0: every unit is 8 raw bytes.
    let uncompressedUnits (s: Stream) =
        fun () ->
            let b = Array.zeroCreate<byte> 8
            if readUpTo s b = 8 then UBytes b else UEnd

    /// Compression 1 and 2: 8 one-byte command codes, then any raw 8-byte values they call for.
    let bytecodeUnits (s: Stream) (bias: float) =
        let cmd = Array.zeroCreate<byte> 8
        let mutable pos = 8
        let mutable finished = false

        let next () =
            let mutable paddingRun = 0
            let mutable result = UEnd
            let mutable produced = false

            while not produced do
                if finished then
                    result <- UEnd
                    produced <- true
                elif pos >= 8 then
                    if readUpTo s cmd = 8 then
                        pos <- 0
                    else
                        finished <- true
                        result <- UEnd
                        produced <- true
                else
                    let code = cmd[pos]
                    pos <- pos + 1

                    match code with
                    | 0uy ->
                        paddingRun <- paddingRun + 1

                        if paddingRun > BinaryLimits.maxPaddingRun then
                            raise (
                                InvalidDataException(
                                    sprintf
                                        "Bytecode stream exceeded %d consecutive padding bytes."
                                        BinaryLimits.maxPaddingRun
                                )
                            )
                    | 252uy ->
                        finished <- true
                        result <- UEnd
                        produced <- true
                    | 253uy ->
                        let b = Array.zeroCreate<byte> 8

                        if readUpTo s b = 8 then
                            result <- UBytes b
                        else
                            finished <- true
                            result <- UEnd

                        produced <- true
                    | 254uy ->
                        result <- USpaces
                        produced <- true
                    | 255uy ->
                        result <- USysMis
                        produced <- true
                    | c ->
                        result <- UNum(float c - bias)
                        produced <- true

            result

        next

    /// .zsav: the bytecode stream is cut into zlib blocks, located by a trailer at the end of
    /// the file. `src` must be positioned at the zlib header that follows the dictionary.
    let zsavStream (src: Src) : Stream =
        let s = src.Stream
        let _zheaderOfs = src.Int64()
        let ztrailerOfs = src.Int64()
        let _ztrailerLen = src.Int64()

        if ztrailerOfs < 0L || (s.CanSeek && ztrailerOfs > s.Length - 24L) then
            raise (InvalidDataException(sprintf "Invalid .zsav trailer offset %d." ztrailerOfs))

        s.Position <- ztrailerOfs
        let _bias = src.Int64()
        let _zero = src.Int64()
        let _blockSize = src.Int32()
        let nBlocks = src.Int32()

        if nBlocks < 0 then
            raise (InvalidDataException(sprintf "Negative .zsav block count %d." nBlocks))

        if s.CanSeek && int64 nBlocks * 24L > src.Remaining then
            raise (InvalidDataException(sprintf ".zsav block count %d exceeds remaining stream bytes." nBlocks))

        let blocks =
            [ for _ in 1..nBlocks do
                  let _uncompressedOfs = src.Int64()
                  let compressedOfs = src.Int64()
                  let uncompressedSize = src.Int32()
                  let compressedSize = src.Int32()

                  if compressedSize < 0 || compressedSize > BinaryLimits.maxBlockBytes then
                      raise (InvalidDataException(sprintf "Invalid .zsav compressed block size %d." compressedSize))

                  if uncompressedSize < 0 || uncompressedSize > BinaryLimits.maxBlockBytes then
                      raise (InvalidDataException(sprintf "Invalid .zsav uncompressed block size %d." uncompressedSize))

                  if
                      compressedOfs < 0L
                      || (s.CanSeek
                          && (compressedOfs > s.Length || int64 compressedSize > s.Length - compressedOfs))
                  then
                      raise (
                          InvalidDataException(
                              sprintf "Invalid .zsav compressed block range [%d, +%d)." compressedOfs compressedSize
                          )
                      )

                  compressedOfs, compressedSize, uncompressedSize ]

        let openBlock (ofs: int64, compLen: int, uncompLen: int) () =
            if compLen = 0 then
                if uncompLen > 0 then
                    raise (InvalidDataException("Empty .zsav compressed block declares non-zero uncompressed size."))

                new MemoryStream(Array.empty<byte>, false) :> Stream
            else
                s.Position <- ofs
                let buf = Array.zeroCreate<byte> compLen
                s.ReadExactly(buf, 0, compLen)
                let z = new ZLibStream(new MemoryStream(buf), CompressionMode.Decompress)
                new BoundedDecompressStream(z, int64 uncompLen) :> Stream

        new ConcatStream(blocks |> Seq.map openBlock) :> Stream
