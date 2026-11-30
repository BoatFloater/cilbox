using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Cilbox
{
	/// <summary>
	/// Mirrors the wire layout of a single type-pool entry. Captured during
	/// <see cref="WriteContext.InternType"/> so the pooled writer can dump entries
	/// straight to the wire without re-walking child TDs.
	/// </summary>
	public struct TypePoolEntry
	{
		public const int MaxExpandedNodes = 1024;

		public int asmIdx;
		public int typeIdx;
		public int genIdx;
		public int[] argIdx; // null when not generic
		public int underIdx;

		/// <summary>
		/// Writes this entry as [asmIdx][typeIdx][genIdx][argCount][argIdx...][underIdx], all 7-bit encoded.
		/// </summary>
		public void Write(List<byte> buf)
		{
			BinaryHelper.Write7BitEncodedInt(buf, asmIdx);
			BinaryHelper.Write7BitEncodedInt(buf, typeIdx);
			BinaryHelper.Write7BitEncodedInt(buf, genIdx);
			int argCount = argIdx?.Length ?? 0;
			BinaryHelper.Write7BitEncodedInt(buf, argCount);
			for (int i = 0; i < argCount; i++)
				BinaryHelper.Write7BitEncodedInt(buf, argIdx[i]);
			BinaryHelper.Write7BitEncodedInt(buf, underIdx);
		}

		/// <summary>
		/// Reads one entry written by <see cref="Write"/> and builds its type descriptor directly,
		/// looking strings up in <paramref name="strings"/> and children in the already-resolved
		/// <paramref name="typesSoFar"/>. Single pass so no intermediate entry or index array is allocated.
		/// Untrusted input: string indices must be in range, children must be earlier entries, and the
		/// fully expanded descriptor tree is capped at <see cref="MaxExpandedNodes"/> so that recursive
		/// walkers can neither blow the stack nor take exponential time. <paramref name="nodeCounts"/>
		/// carries the expanded size of every entry read so far.
		/// </summary>
		public static SerializedTypeDescriptor ReadDescriptor(byte[] buf, ref int pos, string[] strings, SerializedTypeDescriptor[] typesSoFar, int[] nodeCounts, int index)
		{
			int asmIdx = BinaryHelper.ReadIndex(buf, ref pos, strings.Length);
			int typeIdx = BinaryHelper.ReadIndex(buf, ref pos, strings.Length);
			int genIdx = BinaryHelper.ReadIndex(buf, ref pos, strings.Length);
			int argCount = BinaryHelper.Read7BitEncodedInt(buf, ref pos);
			if ((uint)argCount > MaxExpandedNodes)
				throw new CilboxException($"Binary type pool entry {index} has {argCount} generic arguments");

			int nodes = 1;
			SerializedTypeDescriptor[] args = null;
			if (argCount > 0)
			{
				args = new SerializedTypeDescriptor[argCount];
				for (int i = 0; i < argCount; i++)
				{
					int child = ReadChildIndex(buf, ref pos, index);
					args[i] = typesSoFar[child];
					nodes = AddNodes(nodes, nodeCounts[child], index);
				}
			}
			int underIdx = BinaryHelper.Read7BitEncodedInt(buf, ref pos);

			var td = new SerializedTypeDescriptor();
			td.assemblyName = strings[asmIdx];
			td.typeName = strings[typeIdx];
			if (genIdx != 0)
				td.genericName = strings[genIdx];
			// argCount == 0 ⇒ genericArgs stays null, preserving IsGeneric semantics.
			td.genericArgs = args;
			if (underIdx != 0)
			{
				CheckChildIndex(underIdx, index);
				td.underlyingType = typesSoFar[underIdx];
				nodes = AddNodes(nodes, nodeCounts[underIdx], index);
			}
			nodeCounts[index] = nodes;
			return td;
		}

		/// <summary>
		/// Reads a whole type pool: [count][entry...]. Entry 0 is the null sentinel and is returned as null.
		/// </summary>
		public static SerializedTypeDescriptor[] ReadPool(byte[] buf, ref int pos, string[] strings)
		{
			int count = BinaryHelper.Read7BitEncodedInt(buf, ref pos);
			// The sentinel is always present, and an entry takes at least MinWireSize bytes.
			if (count < 1 || count > (buf.Length - pos) / MinWireSize)
				throw new CilboxException($"Binary type pool count {count} is invalid for {buf.Length - pos} remaining bytes");

			var types = new SerializedTypeDescriptor[count];
			var nodeCounts = new int[count];
			// Each entry's children always have lower indices, so a single linear
			// pass suffices. Slot 0 is read like the others (its all-zero indices
			// dereference null strings) and then overridden to null afterward.
			for (int i = 0; i < count; i++)
				types[i] = ReadDescriptor(buf, ref pos, strings, types, nodeCounts, i);
			types[0] = null;
			return types;
		}

		// asmIdx, typeIdx, genIdx, argCount and underIdx are one byte each at minimum.
		const int MinWireSize = 5;

		private static int ReadChildIndex(byte[] buf, ref int pos, int index)
		{
			int child = BinaryHelper.Read7BitEncodedInt(buf, ref pos);
			CheckChildIndex(child, index);
			return child;
		}

		private static void CheckChildIndex(int child, int index)
		{
			if (child <= 0 || child >= index)
				throw new CilboxException($"Binary type pool entry {index} references invalid child {child}");
		}

		private static int AddNodes(int nodes, int childNodes, int index)
		{
			nodes += childNodes;
			if (nodes > MaxExpandedNodes)
				throw new CilboxException($"Binary type pool entry {index} expands to more than {MaxExpandedNodes} types");
			return nodes;
		}
	}

	/// <summary>
	/// Write-side context for the deflated payload. Carries the byte buffer being
	/// appended to plus the deduplicating string and type pools. Strings written via
	/// the pooled helpers are emitted as 7-bit-encoded indices into <see cref="poolOrder"/>;
	/// TD references are emitted as 7-bit-encoded indices into <see cref="typeOrder"/>.
	/// Both pools are serialized once at the head of the deflated payload.
	/// </summary>
	public class WriteContext
	{
		public List<byte> body = new List<byte>();
		public Dictionary<string, int> poolIndex = new Dictionary<string, int>();
		public List<string> poolOrder = new List<string>(); // index 0 reserved for null

		// Type pool. typeOrder[0] is the null sentinel; typePoolEntries[0] is the
		// all-zero entry mirroring that slot on the wire.
		public Dictionary<string, int> typeKeyIndex = new Dictionary<string, int>();
		public List<SerializedTypeDescriptor> typeOrder = new List<SerializedTypeDescriptor>();
		public List<TypePoolEntry> typePoolEntries = new List<TypePoolEntry>();

		public WriteContext()
		{
			poolOrder.Add(null); // slot 0 is the null sentinel
			typeOrder.Add(null);
			typePoolEntries.Add(default); // all-zero entry
		}

		public int InternString(string s)
		{
			if (s == null) return 0;
			if (poolIndex.TryGetValue(s, out int idx)) return idx;
			idx = poolOrder.Count;
			poolOrder.Add(s);
			poolIndex[s] = idx;
			return idx;
		}

		/// <summary>
		/// Interns a type descriptor and returns its pool index. Recurses into
		/// children first so the resulting wire layout is topologically ordered:
		/// every child's index is strictly less than its parent's.
		/// </summary>
		public int InternType(SerializedTypeDescriptor td)
		{
			if (td == null) return 0;

			// Recurse into children first so child indices are assigned before the parent.
			int underIdx = td.HasUnderlyingType ? InternType(td.underlyingType) : 0;
			int[] argIdx = null;
			if (td.IsGeneric)
			{
				argIdx = new int[td.genericArgs.Length];
				for (int i = 0; i < td.genericArgs.Length; i++)
					argIdx[i] = InternType(td.genericArgs[i]);
			}

			int asmIdx = InternString(td.assemblyName);
			int typeIdx = InternString(td.typeName);
			int genIdx = td.IsGeneric ? InternString(td.genericName) : 0;

			// Build a stable key from the resolved integer indices. Allocates a
			// string per intern lookup; acceptable since write-side intern is not
			// the runtime hot path.
			var sb = new StringBuilder();
			sb.Append(asmIdx).Append('|');
			sb.Append(typeIdx).Append('|');
			sb.Append(genIdx).Append('|');
			sb.Append(underIdx).Append('|');
			if (argIdx != null)
			{
				for (int i = 0; i < argIdx.Length; i++)
				{
					if (i > 0) sb.Append(',');
					sb.Append(argIdx[i]);
				}
			}
			string key = sb.ToString();

			if (typeKeyIndex.TryGetValue(key, out int idx)) return idx;
			idx = typeOrder.Count;
			typeOrder.Add(td);
			typePoolEntries.Add(new TypePoolEntry
			{
				asmIdx = asmIdx,
				typeIdx = typeIdx,
				genIdx = genIdx,
				argIdx = argIdx,
				underIdx = underIdx,
			});
			typeKeyIndex[key] = idx;
			return idx;
		}
	}

	/// <summary>
	/// Read-side context. Carries the deflated payload buffer plus the decoded
	/// string and type pools. Passed by ref to every Serialized*.Read method.
	/// Cannot be boxed or used as a generic type argument — only as a ref parameter.
	/// </summary>
	public ref struct ReadContext
	{
		public byte[] buf;
		public int pos;
		public string[] strings;
		public SerializedTypeDescriptor[] types;
		public int depth; // current array nesting, see BinaryHelper.MaxNestingDepth
	}

	/// <summary>
	/// Similar to BinaryReady/BinaryWriter but uses stack-allocated buffers to avoid heap allocations.
	/// The Read helpers treat the buffer as untrusted: every length, count and index is validated,
	/// and a struct read loop can only move forward, so malformed data throws a
	/// <see cref="CilboxException"/> instead of looping, recursing or allocating without bound.
	/// </summary>
	public static class BinaryHelper
	{
		/// <summary>Deepest array-of-struct nesting a payload may use.</summary>
		public const int MaxNestingDepth = 64;

		public static void Write7BitEncodedInt(List<byte> buf, int value)
		{
			uint v = (uint)value;
			while (v >= 0x80)
			{
				buf.Add((byte)(v | 0x80));
				v >>= 7;
			}
			buf.Add((byte)v);
		}

		public static int Read7BitEncodedInt(byte[] buf, ref int pos)
		{
			int result = 0;
			// An int takes at most 5 bytes; a longer run of continuation bytes is malformed.
			for (int shift = 0; shift < 35; shift += 7)
			{
				byte b = buf[pos++];
				result |= (b & 0x7F) << shift;
				if ((b & 0x80) == 0) return result;
			}

			throw new CilboxException("Malformed 7-bit encoded int in binary payload");
		}

		/// <summary>
		/// Throws unless <paramref name="len"/> bytes are available at <paramref name="pos"/>.
		/// </summary>
		public static void CheckLength(byte[] buf, int pos, int len, string what)
		{
			if (len < 0 || len > buf.Length - pos)
				throw new CilboxException($"Binary {what} length {len} at {pos} exceeds the {buf.Length} byte payload");
		}

		/// <summary>
		/// Reads a 7-bit encoded index and checks it is below <paramref name="length"/>.
		/// </summary>
		public static int ReadIndex(byte[] buf, ref int pos, int length)
		{
			int idx = Read7BitEncodedInt(buf, ref pos);
			if ((uint)idx >= (uint)length)
				throw new CilboxException($"Binary pool index {idx} out of range (pool size {length})");
			return idx;
		}

		/// <summary>
		/// Reads an int32 element count. Each element takes at least one byte, so a count larger than
		/// the bytes left is malformed and rejected before anything is allocated for it.
		/// </summary>
		public static int ReadCount(byte[] buf, ref int pos)
		{
			int count = ReadInt(buf, ref pos);
			CheckLength(buf, pos, count, "element count");
			return count;
		}

		/// <summary>
		/// Reads a string pool: [count][string...]. Entry 0 is the null sentinel and is returned as null.
		/// </summary>
		public static string[] ReadStringPool(byte[] buf, ref int pos)
		{
			int count = Read7BitEncodedInt(buf, ref pos);
			// The sentinel is always present, and every string takes at least one byte (its length prefix).
			if (count < 1)
				throw new CilboxException($"Binary string pool count {count} is invalid");
			CheckLength(buf, pos, count, "string pool count");

			string[] pool = new string[count];
			for (int i = 0; i < count; i++)
				pool[i] = ReadString(buf, ref pos);
			// Slot 0 is the null sentinel; written as "" on the wire.
			pool[0] = null;
			return pool;
		}

		public static int ReadInt(byte[] buf, ref int pos)
		{
			int v = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(pos));
			pos += 4;
			return v;
		}

		public static uint ReadUInt(byte[] buf, ref int pos)
		{
			uint v = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos));
			pos += 4;
			return v;
		}

		public static string ReadString(byte[] buf, ref int pos)
		{
			int len = Read7BitEncodedInt(buf, ref pos);
			CheckLength(buf, pos, len, "string");
			string s = Encoding.UTF8.GetString(buf, pos, len);
			pos += len;
			return s;
		}

		public static string ReadPooledString(byte[] buf, ref int pos, string[] pool)
			=> pool[ReadIndex(buf, ref pos, pool.Length)];

		public static string ReadPooledString(ref ReadContext ctx)
			=> ctx.strings[ReadIndex(ctx.buf, ref ctx.pos, ctx.strings.Length)];

		public static byte ReadByte(byte[] buf, ref int pos) => buf[pos++];

		public static bool ReadBool(byte[] buf, ref int pos) => buf[pos++] != 0;

		public static short ReadShort(byte[] buf, ref int pos)
		{
			short v = BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(pos));
			pos += 2;
			return v;
		}

		public static ushort ReadUShort(byte[] buf, ref int pos)
		{
			ushort v = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(pos));
			pos += 2;
			return v;
		}

		public static sbyte ReadSByte(byte[] buf, ref int pos) => (sbyte)buf[pos++];

		public static long ReadLong(byte[] buf, ref int pos)
		{
			long v = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(pos));
			pos += 8;
			return v;
		}

		public static ulong ReadULong(byte[] buf, ref int pos)
		{
			ulong v = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(pos));
			pos += 8;
			return v;
		}

		public static float ReadFloat(byte[] buf, ref int pos)
		{
			int bits = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(pos));
			pos += 4;
			return BitConverter.Int32BitsToSingle(bits);
		}

		public static double ReadDouble(byte[] buf, ref int pos)
		{
			long bits = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(pos));
			pos += 8;
			return BitConverter.Int64BitsToDouble(bits);
		}

		public static byte[] ReadBlob(byte[] buf, ref int pos)
		{
			int len = Read7BitEncodedInt(buf, ref pos);
			if (len == 0) return Array.Empty<byte>();
			CheckLength(buf, pos, len, "blob");
			byte[] b = new byte[len];
			Buffer.BlockCopy(buf, pos, b, 0, len);
			pos += len;
			return b;
		}

		public static void WriteInt(List<byte> buf, int v)
		{
			Span<byte> tmp = stackalloc byte[4];
			BinaryPrimitives.WriteInt32LittleEndian(tmp, v);
			buf.Add(tmp[0]); buf.Add(tmp[1]); buf.Add(tmp[2]); buf.Add(tmp[3]);
		}

		public static void WriteUInt(List<byte> buf, uint v)
		{
			Span<byte> tmp = stackalloc byte[4];
			BinaryPrimitives.WriteUInt32LittleEndian(tmp, v);
			buf.Add(tmp[0]); buf.Add(tmp[1]); buf.Add(tmp[2]); buf.Add(tmp[3]);
		}

		public static void WriteString(List<byte> buf, string s)
		{
			int len = Encoding.UTF8.GetByteCount(s);
			Write7BitEncodedInt(buf, len);
			byte[] bytes = Encoding.UTF8.GetBytes(s);
			buf.AddRange(bytes);
		}

		public static void WritePooledString(WriteContext ctx, string s)
		{
			Write7BitEncodedInt(ctx.body, ctx.InternString(s));
		}

		public static void WritePooledType(WriteContext ctx, SerializedTypeDescriptor td)
		{
			Write7BitEncodedInt(ctx.body, ctx.InternType(td));
		}

		public static SerializedTypeDescriptor ReadPooledType(ref ReadContext ctx)
			=> ctx.types[ReadIndex(ctx.buf, ref ctx.pos, ctx.types.Length)];

		public static void WriteByte(List<byte> buf, byte v) => buf.Add(v);

		public static void WriteBool(List<byte> buf, bool v) => buf.Add(v ? (byte)1 : (byte)0);

		public static void WriteShort(List<byte> buf, short v)
		{
			Span<byte> tmp = stackalloc byte[2];
			BinaryPrimitives.WriteInt16LittleEndian(tmp, v);
			buf.Add(tmp[0]); buf.Add(tmp[1]);
		}

		public static void WriteUShort(List<byte> buf, ushort v)
		{
			Span<byte> tmp = stackalloc byte[2];
			BinaryPrimitives.WriteUInt16LittleEndian(tmp, v);
			buf.Add(tmp[0]); buf.Add(tmp[1]);
		}

		public static void WriteSByte(List<byte> buf, sbyte v) => buf.Add((byte)v);

		public static void WriteLong(List<byte> buf, long v)
		{
			Span<byte> tmp = stackalloc byte[8];
			BinaryPrimitives.WriteInt64LittleEndian(tmp, v);
			for (int i = 0; i < 8; i++) buf.Add(tmp[i]);
		}

		public static void WriteULong(List<byte> buf, ulong v)
		{
			Span<byte> tmp = stackalloc byte[8];
			BinaryPrimitives.WriteUInt64LittleEndian(tmp, v);
			for (int i = 0; i < 8; i++) buf.Add(tmp[i]);
		}

		public static void WriteFloat(List<byte> buf, float v)
		{
			Span<byte> tmp = stackalloc byte[4];
			BinaryPrimitives.WriteInt32LittleEndian(tmp, BitConverter.SingleToInt32Bits(v));
			buf.Add(tmp[0]); buf.Add(tmp[1]); buf.Add(tmp[2]); buf.Add(tmp[3]);
		}

		public static void WriteDouble(List<byte> buf, double v)
		{
			Span<byte> tmp = stackalloc byte[8];
			BinaryPrimitives.WriteInt64LittleEndian(tmp, BitConverter.DoubleToInt64Bits(v));
			for (int i = 0; i < 8; i++) buf.Add(tmp[i]);
		}

		public static void WriteBlob(List<byte> buf, byte[] data)
		{
			Write7BitEncodedInt(buf, data.Length);
			buf.AddRange(data);
		}

		public delegate T ReadFunc<T>(ref ReadContext ctx);

		/// <summary>
		/// Reads an array of structs. Every element must consume at least one byte (the struct end marker,
		/// or a pool index), which is what lets the count be validated against the bytes left.
		/// </summary>
		public static T[] ReadArray<T>(ref ReadContext ctx, ReadFunc<T> readElement)
		{
			int count = ReadCount(ctx.buf, ref ctx.pos);
			if (count == 0) return Array.Empty<T>();
			if (++ctx.depth > MaxNestingDepth)
				throw new CilboxException($"Binary payload nests arrays deeper than {MaxNestingDepth} levels");
			T[] arr = new T[count];
			for (int i = 0; i < count; i++)
				arr[i] = readElement(ref ctx);
			ctx.depth--;
			return arr;
		}

		public static void WriteArray<T>(List<byte> buf, T[] arr, Action<T> writeElement)
		{
			int count = arr?.Length ?? 0;
			WriteInt(buf, count);
			for (int i = 0; i < count; i++)
				writeElement(arr[i]);
		}

		// ── Token-based field serialization ──
		// Format per field: [token:byte] [length:int32] [payload:bytes...]
		// End of struct:    [0x00]

		public const byte EndOfStruct = 0;

		/// <summary>
		/// Writes a length-prefixed field: token byte, int32 payload length, then payload.
		/// </summary>
		public static void WriteField(List<byte> buf, byte token, Action<List<byte>> writePayload)
		{
			buf.Add(token);
			int lengthPos = buf.Count;
			buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0); // placeholder length
			int dataStart = buf.Count;
			writePayload(buf);
			int dataLen = buf.Count - dataStart;
			Span<byte> tmp = stackalloc byte[4];
			BinaryPrimitives.WriteInt32LittleEndian(tmp, dataLen);
			buf[lengthPos] = tmp[0];
			buf[lengthPos + 1] = tmp[1];
			buf[lengthPos + 2] = tmp[2];
			buf[lengthPos + 3] = tmp[3];
		}

		/// <summary>
		/// Context-aware variant of <see cref="WriteField(List{byte},byte,Action{List{byte}})"/>
		/// for payloads that need access to the string pool.
		/// </summary>
		public static void WriteField(WriteContext ctx, byte token, Action<WriteContext> writePayload)
		{
			List<byte> buf = ctx.body;
			buf.Add(token);
			int lengthPos = buf.Count;
			buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0); // placeholder length
			int dataStart = buf.Count;
			writePayload(ctx);
			int dataLen = buf.Count - dataStart;
			Span<byte> tmp = stackalloc byte[4];
			BinaryPrimitives.WriteInt32LittleEndian(tmp, dataLen);
			buf[lengthPos] = tmp[0];
			buf[lengthPos + 1] = tmp[1];
			buf[lengthPos + 2] = tmp[2];
			buf[lengthPos + 3] = tmp[3];
		}

		public static void WriteEndStruct(List<byte> buf) => buf.Add(EndOfStruct);

		// ── WriteField convenience overloads (avoid lambda allocation for common types) ──

		public static void WriteFieldString(List<byte> buf, byte token, string value)
		{
			WriteField(buf, token, b => WriteString(b, value));
		}

		public static void WriteFieldPooledString(WriteContext ctx, byte token, string value)
		{
			WriteField(ctx, token, c => WritePooledString(c, value));
		}

		/// <summary>
		/// Emits a TLV field whose payload is a 7-bit-encoded index into the type pool.
		/// Inlines the field header to avoid closure allocation per reference site.
		/// </summary>
		public static void WriteFieldPooledType(WriteContext ctx, byte token, SerializedTypeDescriptor td)
		{
			int idx = ctx.InternType(td);
			List<byte> buf = ctx.body;
			buf.Add(token);
			int lengthPos = buf.Count;
			buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
			int dataStart = buf.Count;
			Write7BitEncodedInt(buf, idx);
			int dataLen = buf.Count - dataStart;
			Span<byte> tmp = stackalloc byte[4];
			BinaryPrimitives.WriteInt32LittleEndian(tmp, dataLen);
			buf[lengthPos] = tmp[0];
			buf[lengthPos + 1] = tmp[1];
			buf[lengthPos + 2] = tmp[2];
			buf[lengthPos + 3] = tmp[3];
		}

		public static void WriteFieldInt(List<byte> buf, byte token, int value)
		{
			WriteField(buf, token, b => WriteInt(b, value));
		}

		public static void WriteFieldBool(List<byte> buf, byte token, bool value)
		{
			WriteField(buf, token, b => WriteBool(b, value));
		}

		public static void WriteFieldByte(List<byte> buf, byte token, byte value)
		{
			WriteField(buf, token, b => WriteByte(b, value));
		}

		public static void WriteFieldLong(List<byte> buf, byte token, long value)
		{
			WriteField(buf, token, b => WriteLong(b, value));
		}

		public static void WriteFieldBlob(List<byte> buf, byte token, byte[] value)
		{
			WriteField(buf, token, b => WriteBlob(b, value));
		}

		/// <summary>
		/// Writes fields via the callback, then automatically appends EndOfStruct.
		/// </summary>
		public static void WriteStruct(List<byte> buf, Action<List<byte>> writeFields)
		{
			writeFields(buf);
			WriteEndStruct(buf);
		}

		/// <summary>
		/// Context-aware variant of <see cref="WriteStruct(List{byte},Action{List{byte}})"/>.
		/// </summary>
		public static void WriteStruct(WriteContext ctx, Action<WriteContext> writeFields)
		{
			writeFields(ctx);
			WriteEndStruct(ctx.body);
		}

		/// <summary>
		/// Reads the next field token. Returns EndOfStruct (0) at struct boundary.
		/// </summary>
		public static byte ReadFieldToken(byte[] buf, ref int pos)
		{
			if ((uint)pos >= (uint)buf.Length)
				throw new CilboxException("Binary payload ended inside a struct");
			return buf[pos++];
		}

		/// <summary>
		/// Reads the int32 field payload length and returns the end position of the field.
		/// The length is validated against the payload size. The caller reads the payload, then
		/// calls <see cref="EndField"/> to land on the end of the field.
		/// </summary>
		public static int ReadFieldLength(byte[] buf, ref int pos)
		{
			int len = ReadInt(buf, ref pos);
			CheckLength(buf, pos, len, "field");
			return pos + len;
		}

		/// <summary>
		/// Finishes a field: the payload reader must not have gone past the declared field length.
		/// Together with <see cref="ReadFieldLength"/> this means <c>pos</c> never moves backwards, so a
		/// struct read loop consumes at least the 5 header bytes per iteration and always terminates.
		/// </summary>
		public static void EndField(ref ReadContext ctx, int fieldEnd)
		{
			if (ctx.pos > fieldEnd)
				throw new CilboxException($"Binary field payload overran its declared length (read to {ctx.pos}, field ends at {fieldEnd})");
			ctx.pos = fieldEnd;
		}

		/// <summary>
		/// Skips an unknown field by reading its length prefix and advancing past the payload.
		/// </summary>
		public static void SkipField(byte[] buf, ref int pos)
		{
			pos = ReadFieldLength(buf, ref pos);
		}
	}

	public class SerializedTypeDescriptor
	{
		public string assemblyName;
		public string typeName;
		// Generic fields (present when genericArgs token written)
		public string genericName;
		public SerializedTypeDescriptor[] genericArgs;
		// Underlying type (present when underlyingType token written)
		public SerializedTypeDescriptor underlyingType;

		public bool IsGeneric => genericArgs != null && genericArgs.Length > 0;
		public bool HasUnderlyingType => underlyingType != null;

		// Mirrors CilboxUtil.GetSerializeeFromNativeType key order: a, then
		// (n, gn, g) for generics or (n, [ut]) otherwise.
		public Serializee ToSerializee()
		{
			Dictionary<String, Serializee> ret = new Dictionary<String, Serializee>();
			ret["a"] = new Serializee( assemblyName );
			if( IsGeneric )
			{
				ret["n"] = new Serializee( typeName );
				ret["gn"] = new Serializee( genericName );
				Serializee[] sg = new Serializee[genericArgs.Length];
				for( int i = 0; i < genericArgs.Length; i++ )
					sg[i] = genericArgs[i].ToSerializee();
				ret["g"] = new Serializee( sg );
			}
			else
			{
				ret["n"] = new Serializee( typeName );
				if( underlyingType != null )
					ret["ut"] = underlyingType.ToSerializee();
			}
			return new Serializee( ret );
		}

		public static SerializedTypeDescriptor FromSerializee( Serializee s )
		{
			Dictionary<String, Serializee> m = s.AsMap();
			SerializedTypeDescriptor td = new SerializedTypeDescriptor();
			td.assemblyName = m["a"].AsString();
			td.typeName = m["n"].AsString();
			if( m.TryGetValue( "g", out Serializee g ) )
			{
				td.genericName = m["gn"].AsString();
				Serializee[] ga = g.AsArray();
				td.genericArgs = new SerializedTypeDescriptor[ga.Length];
				for( int i = 0; i < ga.Length; i++ )
					td.genericArgs[i] = FromSerializee( ga[i] );
			}
			if( m.TryGetValue( "ut", out Serializee ut ) )
				td.underlyingType = FromSerializee( ut );
			return td;
		}

		public static SerializedTypeDescriptor[] FromSerializeeArray(Serializee s)
		{
			Serializee[] sArr = s.AsArray();
			SerializedTypeDescriptor[] tdArr = new SerializedTypeDescriptor[sArr.Length];
			for (int i = 0; i < sArr.Length; i++)
			{
				tdArr[i] = FromSerializee(sArr[i]);
			}
			return tdArr;
		}
	}

	public class SerializedField
	{
		public string name;
		public SerializedTypeDescriptor type;

		// The same struct is serialized with two different type-key schemes:
		//  - class fields use "type"
		//  - method locals / parameters use "dt"
		private Serializee ToSerializeeWithTypeKey( String typeKey )
		{
			Dictionary<String, Serializee> ret = new Dictionary<String, Serializee>();
			ret["name"] = new Serializee( name );
			ret[typeKey] = type.ToSerializee();
			return new Serializee( ret );
		}

		public Serializee ToClassFieldSerializee() => ToSerializeeWithTypeKey( "type" );
		public Serializee ToMethodFieldSerializee() => ToSerializeeWithTypeKey( "dt" );

		private static SerializedField FromSerializeeWithTypeKey( Serializee s, String typeKey )
		{
			Dictionary<String, Serializee> m = s.AsMap();
			SerializedField f = new SerializedField();
			f.name = m["name"].AsString();
			f.type = SerializedTypeDescriptor.FromSerializee( m[typeKey] );
			return f;
		}

		public static SerializedField FromClassFieldSerializee( Serializee s ) => FromSerializeeWithTypeKey( s, "type" );
		public static SerializedField FromMethodFieldSerializee( Serializee s ) => FromSerializeeWithTypeKey( s, "dt" );
	}

	public class SerializedExceptionHandler
	{
		public int flags;
		public int tryOffset;
		public int tryLength;
		public int handlerOffset;
		public int handlerLength;
		public bool hasCatchType;
		public SerializedTypeDescriptor catchType;

		const byte T_Flags = 1;
		const byte T_TryOffset = 2;
		const byte T_TryLength = 3;
		const byte T_HandlerOffset = 4;
		const byte T_HandlerLength = 5;
		const byte T_CatchType = 6; // presence implies hasCatchType=true

		public static readonly BinaryHelper.ReadFunc<SerializedExceptionHandler> ReadDelegate = Read;

		public static SerializedExceptionHandler Read(ref ReadContext ctx)
		{
			var eh = new SerializedExceptionHandler();
			while (true)
			{
				byte token = BinaryHelper.ReadFieldToken(ctx.buf, ref ctx.pos);
				if (token == BinaryHelper.EndOfStruct) break;
				int fieldEnd = BinaryHelper.ReadFieldLength(ctx.buf, ref ctx.pos);
				switch (token)
				{
					case T_Flags: eh.flags = BinaryHelper.ReadInt(ctx.buf, ref ctx.pos); break;
					case T_TryOffset: eh.tryOffset = BinaryHelper.ReadInt(ctx.buf, ref ctx.pos); break;
					case T_TryLength: eh.tryLength = BinaryHelper.ReadInt(ctx.buf, ref ctx.pos); break;
					case T_HandlerOffset: eh.handlerOffset = BinaryHelper.ReadInt(ctx.buf, ref ctx.pos); break;
					case T_HandlerLength: eh.handlerLength = BinaryHelper.ReadInt(ctx.buf, ref ctx.pos); break;
					case T_CatchType:
						eh.hasCatchType = true;
						eh.catchType = BinaryHelper.ReadPooledType(ref ctx);
						break;
				}
				BinaryHelper.EndField(ref ctx, fieldEnd);
			}
			return eh;
		}

		public void Write(WriteContext ctx)
		{
			BinaryHelper.WriteStruct(ctx, c =>
			{
				BinaryHelper.WriteFieldInt(c.body, T_Flags, flags);
				BinaryHelper.WriteFieldInt(c.body, T_TryOffset, tryOffset);
				BinaryHelper.WriteFieldInt(c.body, T_TryLength, tryLength);
				BinaryHelper.WriteFieldInt(c.body, T_HandlerOffset, handlerOffset);
				BinaryHelper.WriteFieldInt(c.body, T_HandlerLength, handlerLength);
				if (hasCatchType)
					BinaryHelper.WriteFieldPooledType(c, T_CatchType, catchType);
			});
		}

		public Serializee ToSerializee()
		{
			Dictionary<String, Serializee> ret = new Dictionary<String, Serializee>();
			ret["flags"] = new Serializee(flags.ToString());
			ret["tryOff"] = new Serializee(tryOffset.ToString());
			ret["tryLen"] = new Serializee(tryLength.ToString());
			ret["hOff"] = new Serializee(handlerOffset.ToString());
			ret["hLen"] = new Serializee(handlerLength.ToString());
			if (hasCatchType)
				ret["cType"] = catchType.ToSerializee();
			return new Serializee(ret);
		}

		public static SerializedExceptionHandler FromSerializee(Serializee s)
		{
			Dictionary<String, Serializee> m = s.AsMap();
			SerializedExceptionHandler eh = new SerializedExceptionHandler();
			eh.flags = Int32.Parse(m["flags"].AsString());
			eh.tryOffset = Int32.Parse(m["tryOff"].AsString());
			eh.tryLength = Int32.Parse(m["tryLen"].AsString());
			eh.handlerOffset = Int32.Parse(m["hOff"].AsString());
			eh.handlerLength = Int32.Parse(m["hLen"].AsString());
			if (m.TryGetValue("cType", out Serializee cType))
			{
				eh.hasCatchType = true;
				eh.catchType = SerializedTypeDescriptor.FromSerializee( cType );
			}

			return eh;
		}
	}

	public class SerializedMethod
	{
		public string methodName;
		public int maxStack;
		public bool isVoid;
		public bool isStatic;
		public bool isCtor;
		public string fullSignature;
		public byte[] body;
		public SerializedField[] locals;
		public SerializedField[] parameters;
		public SerializedExceptionHandler[] exceptionHandlers;

		// for legacy serializations, methodName is the enclosing Map key, not part of this map.
		// Master MethodProps order: body, [eh], locals, parameters, maxStack,
		// isVoid, isCtor, isStatic, name, fullSignature.
		public Serializee ToSerializee()
		{
			Dictionary<String, Serializee> ret = new Dictionary<String, Serializee>();
			ret["body"] = Serializee.CreateFromBlob( body );

			if( exceptionHandlers != null && exceptionHandlers.Length > 0 )
			{
				Serializee[] eh = new Serializee[exceptionHandlers.Length];
				for( int i = 0; i < exceptionHandlers.Length; i++ )
					eh[i] = exceptionHandlers[i].ToSerializee();
				ret["eh"] = new Serializee( eh );
			}

			Serializee[] loc = new Serializee[locals.Length];
			for( int i = 0; i < locals.Length; i++ )
				loc[i] = locals[i].ToMethodFieldSerializee();
			ret["locals"] = new Serializee( loc );

			Serializee[] par = new Serializee[parameters.Length];
			for( int i = 0; i < parameters.Length; i++ )
				par[i] = parameters[i].ToMethodFieldSerializee();
			ret["parameters"] = new Serializee( par );

			ret["maxStack"] = new Serializee( maxStack.ToString() );
			ret["isVoid"] = new Serializee( isVoid ? "1" : "0" );
			ret["isCtor"] = new Serializee( isCtor ? "1" : "0" );
			ret["isStatic"] = new Serializee( isStatic ? "1" : "0" );
			ret["name"] = new Serializee( methodName );
			ret["fullSignature"] = new Serializee( fullSignature );
			return new Serializee( ret );
		}

		public static SerializedMethod FromSerializee( Serializee s, String methodName )
		{
			Dictionary<String, Serializee> m = s.AsMap();
			SerializedMethod sm = new SerializedMethod();
			sm.methodName = methodName;
			sm.body = m["body"].AsBlob();

			if( m.TryGetValue( "eh", out Serializee ehS ) )
			{
				Serializee[] eh = ehS.AsArray();
				sm.exceptionHandlers = new SerializedExceptionHandler[eh.Length];
				for( int i = 0; i < eh.Length; i++ )
					sm.exceptionHandlers[i] = SerializedExceptionHandler.FromSerializee( eh[i] );
			}
			else
			{
				sm.exceptionHandlers = new SerializedExceptionHandler[0];
			}

			Serializee[] loc = m["locals"].AsArray();
			sm.locals = new SerializedField[loc.Length];
			for( int i = 0; i < loc.Length; i++ )
				sm.locals[i] = SerializedField.FromMethodFieldSerializee( loc[i] );

			Serializee[] par = m["parameters"].AsArray();
			sm.parameters = new SerializedField[par.Length];
			for( int i = 0; i < par.Length; i++ )
				sm.parameters[i] = SerializedField.FromMethodFieldSerializee( par[i] );

			if( m.TryGetValue("isCtor", out Serializee isCtorSer) )
			{
				sm.isCtor = Convert.ToInt32(isCtorSer.AsString()) != 0;
			}
			else
			{
				// Backward compatibility for payloads generated before isCtor existed.
				sm.isCtor = methodName == ".ctor" || methodName == ".cctor" || sm.fullSignature.StartsWith("Void .ctor(") || sm.fullSignature.StartsWith("Void .cctor(");
			}

			sm.maxStack = Int32.Parse( m["maxStack"].AsString() );
			sm.isVoid = Int32.Parse( m["isVoid"].AsString() ) != 0;
			sm.isStatic = Int32.Parse( m["isStatic"].AsString() ) != 0;
			sm.fullSignature = m["fullSignature"].AsString();
			if (m.TryGetValue( "name", out Serializee nameS))
			{
				sm.methodName = nameS.AsString();
			}
			return sm;
		}
	}

	public class SerializedClass
	{
		public string className;
		public SerializedField[] staticFields;
		public SerializedField[] instanceFields;
		public SerializedMethod[] methods;
		public string[] baseClassNames;

		// className is the enclosing Map key. Master classProps order:
		// staticFields, instanceFields, methods (methods is a Map keyed by
		// method name, which collapses overloads to last-value/first-position).
		public Serializee ToSerializee()
		{
			Dictionary<String, Serializee> ret = new Dictionary<String, Serializee>();

			Serializee[] sf = new Serializee[staticFields.Length];
			for( int i = 0; i < staticFields.Length; i++ )
				sf[i] = staticFields[i].ToClassFieldSerializee();
			ret["staticFields"] = new Serializee( sf );

			Serializee[] inf = new Serializee[instanceFields.Length];
			for( int i = 0; i < instanceFields.Length; i++ )
				inf[i] = instanceFields[i].ToClassFieldSerializee();
			ret["instanceFields"] = new Serializee( inf );

			Dictionary<String, Serializee> mm = new Dictionary<String, Serializee>();
			for( int i = 0; i < methods.Length; i++ )
				mm[methods[i].fullSignature] = methods[i].ToSerializee();
			ret["methods"] = new Serializee( mm );

			List<Serializee> bcn = new List<Serializee>();
			foreach (string bc in baseClassNames)
			{
				bcn.Add(new Serializee(bc));
			}
			ret["baseClasses"] = new Serializee(bcn.ToArray());

			return new Serializee( ret );
		}

		public static SerializedClass FromSerializee( Serializee s, String className )
		{
			Dictionary<String, Serializee> m = s.AsMap();
			SerializedClass sc = new SerializedClass();
			sc.className = className;

			Serializee[] sf = m["staticFields"].AsArray();
			sc.staticFields = new SerializedField[sf.Length];
			for( int i = 0; i < sf.Length; i++ )
				sc.staticFields[i] = SerializedField.FromClassFieldSerializee( sf[i] );

			Serializee[] inf = m["instanceFields"].AsArray();
			sc.instanceFields = new SerializedField[inf.Length];
			for( int i = 0; i < inf.Length; i++ )
				sc.instanceFields[i] = SerializedField.FromClassFieldSerializee( inf[i] );

			Dictionary<String, Serializee> mm = m["methods"].AsMap();
			sc.methods = new SerializedMethod[mm.Count];
			int mi = 0;
			foreach( KeyValuePair<String, Serializee> kv in mm )
				sc.methods[mi++] = SerializedMethod.FromSerializee( kv.Value, kv.Key );

			if (m.TryGetValue("baseClasses", out Serializee baseClassesSer))
			{
				Serializee [] bcArr = baseClassesSer.AsArray();
				sc.baseClassNames = new String[bcArr.Length];
				for( int bci = 0; bci < bcArr.Length; bci++ )
					sc.baseClassNames[bci] = bcArr[bci].AsString();
			}
			else
			{
				sc.baseClassNames = new String[0];
			}

			return sc;
		}
	}

	public class SerializedMetadataToken
	{
		// metaTokenIndex is a sequential index for the token particular to this Cilbox.
		// Bytecode operands for this Cilbox reference this value instead of the original CIL one.
		public int metaTokenIndex;
		public byte metaTokenType; // MetaTokenType enum value

		// mtString
		public string stringValue;

		// mtArrayInitializer
		public byte[] arrayInitData;

		// mtType, mtField, mtMethod
		public SerializedTypeDescriptor typeDescriptor;

		// mtField, mtMethod
		public string name;
		public bool isStatic;

		// mtField
		public bool fieldHasIndex;
		public int fieldIndex;

		// mtMethod
		public string methodFullSignature;
		public string methodAssembly;
		public SerializedTypeDescriptor[] methodParameters;
		public SerializedTypeDescriptor[] methodGenericArguments;

		public Serializee ToSerializee()
		{
			Dictionary<String, Serializee> ret = new Dictionary<String, Serializee>();
			MetaTokenType mt = (MetaTokenType)metaTokenType;
			String mtStr = ((int)metaTokenType).ToString();

			switch( mt )
			{
				case MetaTokenType.mtArrayInitializer:
					ret["mt"] = new Serializee( mtStr );
					ret["data"] = Serializee.CreateFromBlob( arrayInitData );
					break;
				case MetaTokenType.mtString:
					ret["mt"] = new Serializee( mtStr );
					ret["s"] = new Serializee( stringValue );
					break;
				case MetaTokenType.mtMethod:
					// Master order: [ga], dt, name, [parameters], fullSignature,
					// isStatic, assembly, mt (mt is written LAST for methods).
					if( methodGenericArguments != null && methodGenericArguments.Length > 0 )
					{
						Serializee[] ga = new Serializee[methodGenericArguments.Length];
						for( int i = 0; i < methodGenericArguments.Length; i++ )
							ga[i] = methodGenericArguments[i].ToSerializee();
						ret["ga"] = new Serializee( ga );
					}
					ret["dt"] = typeDescriptor.ToSerializee();
					ret["name"] = new Serializee( name );
					if( methodParameters != null && methodParameters.Length > 0 )
					{
						Serializee[] par = new Serializee[methodParameters.Length];
						for( int i = 0; i < methodParameters.Length; i++ )
							par[i] = methodParameters[i].ToSerializee();
						ret["parameters"] = new Serializee( par );
					}
					ret["fullSignature"] = new Serializee( methodFullSignature );
					ret["isStatic"] = new Serializee( isStatic ? "1" : "0" );
					ret["assembly"] = new Serializee( methodAssembly );
					ret["mt"] = new Serializee( mtStr );
					break;
				case MetaTokenType.mtField:
					// Master order: mt, dt, name, isStatic, [index] (index appended last).
					ret["mt"] = new Serializee( mtStr );
					ret["dt"] = typeDescriptor.ToSerializee();
					ret["name"] = new Serializee( name );
					ret["isStatic"] = new Serializee( isStatic ? "1" : "0" );
					if( fieldHasIndex )
						ret["index"] = new Serializee( fieldIndex.ToString() );
					break;
				case MetaTokenType.mtType:
					ret["mt"] = new Serializee( mtStr );
					ret["dt"] = typeDescriptor.ToSerializee();
					break;
			}
			return new Serializee( ret );
		}

		public static SerializedMetadataToken FromSerializee( Serializee s, string midStr )
		{
			Dictionary<String, Serializee> m = s.AsMap();
			SerializedMetadataToken t = new SerializedMetadataToken();
			t.metaTokenIndex = Int32.Parse( midStr );
			t.metaTokenType = (byte)Int32.Parse( m["mt"].AsString() );
			MetaTokenType mt = (MetaTokenType)t.metaTokenType;

			switch( mt )
			{
				case MetaTokenType.mtArrayInitializer:
					t.arrayInitData = m["data"].AsBlob();
					break;
				case MetaTokenType.mtString:
					t.stringValue = m["s"].AsString();
					break;
				case MetaTokenType.mtMethod:
					t.typeDescriptor = SerializedTypeDescriptor.FromSerializee( m["dt"] );
					t.name = m["name"].AsString();
					t.methodFullSignature = m["fullSignature"].AsString();
					t.isStatic = Int32.Parse( m["isStatic"].AsString() ) != 0;
					t.methodAssembly = m["assembly"].AsString();
					if( m.TryGetValue( "parameters", out Serializee parS ) )
					{
						Serializee[] par = parS.AsArray();
						t.methodParameters = new SerializedTypeDescriptor[par.Length];
						for( int i = 0; i < par.Length; i++ )
							t.methodParameters[i] = SerializedTypeDescriptor.FromSerializee( par[i] );
					}
					else
					{
						t.methodParameters = new SerializedTypeDescriptor[0];
					}
					if( m.TryGetValue( "ga", out Serializee gaS ) )
					{
						Serializee[] ga = gaS.AsArray();
						t.methodGenericArguments = new SerializedTypeDescriptor[ga.Length];
						for( int i = 0; i < ga.Length; i++ )
							t.methodGenericArguments[i] = SerializedTypeDescriptor.FromSerializee( ga[i] );
					}
					else
					{
						t.methodGenericArguments = new SerializedTypeDescriptor[0];
					}
					break;
				case MetaTokenType.mtField:
					t.typeDescriptor = SerializedTypeDescriptor.FromSerializee( m["dt"] );
					t.name = m["name"].AsString();
					t.isStatic = Int32.Parse( m["isStatic"].AsString() ) != 0;
					if( m.TryGetValue( "index", out Serializee idx ) )
					{
						t.fieldHasIndex = true;
						t.fieldIndex = Int32.Parse( idx.AsString() );
					}
					break;
				case MetaTokenType.mtType:
					t.typeDescriptor = SerializedTypeDescriptor.FromSerializee( m["dt"] );
					break;
			}
			return t;
		}
	}

	public class SerializedEnumValue
	{
		public string name;
		public long value;

		public Serializee ToSerializee()
		{
			Dictionary<String, Serializee> ret = new Dictionary<String, Serializee>();
			ret["n"] = new Serializee( name );
			ret["v"] = new Serializee( value.ToString() );
			return new Serializee( ret );
		}

		public static SerializedEnumValue FromSerializee( Serializee s )
		{
			Dictionary<String, Serializee> m = s.AsMap();
			SerializedEnumValue v = new SerializedEnumValue();
			v.name = m["n"].AsString();
			v.value = Int64.Parse( m["v"].AsString() );
			return v;
		}
	}

	public class SerializedEnum
	{
		public string enumName;
		public SerializedTypeDescriptor underlyingType;
		public SerializedEnumValue[] values;

		// enumName is the enclosing Map key. Master enumProps order: ut, values.
		public Serializee ToSerializee()
		{
			Dictionary<String, Serializee> ret = new Dictionary<String, Serializee>();
			ret["ut"] = underlyingType.ToSerializee();
			Serializee[] vals = new Serializee[values.Length];
			for( int i = 0; i < values.Length; i++ )
				vals[i] = values[i].ToSerializee();
			ret["values"] = new Serializee( vals );
			return new Serializee( ret );
		}

		public static SerializedEnum FromSerializee( Serializee s, String enumName )
		{
			Dictionary<String, Serializee> m = s.AsMap();
			SerializedEnum e = new SerializedEnum();
			e.enumName = enumName;
			e.underlyingType = SerializedTypeDescriptor.FromSerializee( m["ut"] );
			Serializee[] vals = m["values"].AsArray();
			e.values = new SerializedEnumValue[vals.Length];
			for( int i = 0; i < vals.Length; i++ )
				e.values[i] = SerializedEnumValue.FromSerializee( vals[i] );
			return e;
		}
	}

	public class SerializedAssembly
	{
		public SerializedClass[] classes;
		public SerializedMetadataToken[] metadata;
		public SerializedEnum[] enums;

		// Root Map order: classes (keyed className), metadata (keyed by string
		// token index starting at 1), enums (keyed enumName). base64 of the
		// Serializee buffer, byte-for-byte identical to master's assemblyData.
		public string SerializeString()
		{
			Dictionary<String, Serializee> root = new Dictionary<String, Serializee>();

			Dictionary<String, Serializee> cl = new Dictionary<String, Serializee>();
			for( int i = 0; i < classes.Length; i++ )
				cl[classes[i].className] = classes[i].ToSerializee();
			root["classes"] = new Serializee( cl );

			Dictionary<String, Serializee> md = new Dictionary<String, Serializee>();
			for( int i = 0; i < metadata.Length; i++ )
				md[(metadata[i].metaTokenIndex).ToString()] = metadata[i].ToSerializee();
			root["metadata"] = new Serializee( md );

			Dictionary<String, Serializee> en = new Dictionary<String, Serializee>();
			for( int i = 0; i < enums.Length; i++ )
				en[enums[i].enumName] = enums[i].ToSerializee();
			root["enums"] = new Serializee( en );

			return Convert.ToBase64String( new Serializee( root ).DumpAsMemory().ToArray() );
		}

		public static SerializedAssembly DeserializeString( string base64 )
		{
			SerializedAssembly asm = new SerializedAssembly();
			Dictionary<String, Serializee> root =
				new Serializee( Convert.FromBase64String( base64 ), Serializee.ElementType.Map ).AsMap();

			Dictionary<String, Serializee> cl = root["classes"].AsMap();
			asm.classes = new SerializedClass[cl.Count];
			int ci = 0;
			foreach( KeyValuePair<String, Serializee> kv in cl )
				asm.classes[ci++] = SerializedClass.FromSerializee( kv.Value, kv.Key );

			Dictionary<String, Serializee> md = root["metadata"].AsMap();
			asm.metadata = new SerializedMetadataToken[md.Count];
			foreach( KeyValuePair<String, Serializee> kv in md )
			{
				var smt = SerializedMetadataToken.FromSerializee(kv.Value, kv.Key);
				asm.metadata[smt.metaTokenIndex - 1] = smt; // serializee is in a 1-based dict, but store it in a regular 0-based flat array here
			}

			if( root.TryGetValue( "enums", out Serializee enumsS ) )
			{
				Dictionary<String, Serializee> en = enumsS.AsMap();
				asm.enums = new SerializedEnum[en.Count];
				int ei = 0;
				foreach( KeyValuePair<String, Serializee> kv in en )
					asm.enums[ei++] = SerializedEnum.FromSerializee( kv.Value, kv.Key );
			}
			else
			{
				asm.enums = new SerializedEnum[0];
			}

			return asm;
		}
	}

	/// <summary>
	/// Helper to build a SerializedTypeDescriptor from a native System.Type.
	/// Used by the editor compiler to build type descriptors from native System.Type.
	/// </summary>
	public static class SerializedTypeDescriptorBuilder
	{
		public static SerializedTypeDescriptor FromNativeType(Type t)
		{
			var td = new SerializedTypeDescriptor();
			td.assemblyName = t.Assembly.GetName().Name;

			if (t.IsGenericType)
			{
				string genericDefName = t.GetGenericTypeDefinition().FullName;
				// Strip arity markers (`1, `2) from the generic definition name
				var sb = new StringBuilder();
				for (int i = 0; i < genericDefName.Length; i++)
				{
					if (genericDefName[i] != '`')
					{
						sb.Append(genericDefName[i]);
						continue;
					}

					int j = i + 1;
					while (j < genericDefName.Length && char.IsDigit(genericDefName[j]))
						j++;
					if (j == genericDefName.Length || genericDefName[j] == '+' || genericDefName[j] == '[')
						i = j - 1;
				}
				td.typeName = sb.ToString();
				td.genericName = genericDefName;
				Type[] ta = t.GenericTypeArguments;
				td.genericArgs = new SerializedTypeDescriptor[ta.Length];
				for (int i = 0; i < ta.Length; i++)
					td.genericArgs[i] = FromNativeType(ta[i]);
			}
			else
			{
				td.typeName = t.FullName;
				if (t.IsEnum && CilboxUtil.HasCilboxableAttribute(t))
					td.underlyingType = FromNativeType(t.GetEnumUnderlyingType());
			}
			return td;
		}
	}

	public enum ProxyFieldType : byte
	{
		Empty       = 0,  // null field
		String      = 1,  // "s"
		Primitive   = 2,  // "e<StackType>" — primitives and enums
		CilboxRef   = 3,  // "cba" — Cilboxable object reference
		ObjectRef   = 4,  // "obj" — UnityEngine.Object reference
		Array       = 5,  // "a"
		Json        = 6,  // "j" — JsonUtility-serialized struct
	}

	// Primitive-only value payload. 16 bytes (no object slot). NOTE: keep the
	// value-slot field offsets in lockstep with StackElement (offset 8, same
	// union layout) - the consume site copies the 8-byte `l` slot directly into
	// StackElement.l, relying on identical bit layout for b/f/d/l/e.
	[StructLayout(LayoutKind.Explicit)]
	public struct PrimitivePayload
	{
		[FieldOffset(0)] public StackType type;
		[FieldOffset(8)] public bool   b;
		[FieldOffset(8)] public float  f;
		[FieldOffset(8)] public double d;
		[FieldOffset(8)] public long   l;
		[FieldOffset(8)] public ulong  e;

		public void Unbox( object i, StackType st )
		{
			type = st;
			switch( st )
			{
				case StackType.Boolean: this.l = ((bool)i)?1:0; break;
				case StackType.Sbyte:   this.l = (sbyte)i;      break;
				case StackType.Byte:    this.e = (byte)i;       break;
				case StackType.Short:   this.l = (short)i;      break;
				case StackType.Ushort:  this.e = (ushort)i;     break;
				case StackType.Int:     this.l = (int)i;        break;
				case StackType.Uint:    this.e = (uint)i;       break;
				case StackType.Long:    this.l = (long)i;       break;
				case StackType.Ulong:   this.e = (ulong)i;      break;
				case StackType.Float:   this.l = 0; this.f = (float)i;  break;
				case StackType.Double:  this.d = (double)i;     break;
			}
		}

		public void ToStackElement(ref StackElement se)
		{
			se.type = type;
			se.l = l; // copy full 8 bytes
			se.o = null; // clear if previously set
		}
	}

	public class SerializedProxyField
	{
		public byte fieldType;            // ProxyFieldType
		public string fieldName;          // null for non-root (array elements)
		public int matchingInstanceId;    // -1 for non-root

		// String / Json
		public string data;               // value as string / JSON text
		// Primitive
		public PrimitivePayload primitiveValue;  // primitiveValue.type holds the StackType

		// CilboxRef / ObjectRef
		public int fieldObjectIndex;      // index into fieldsObjects
		public bool objectRefIsNull;      // true when the original ref was null
		public string objectRefName;      // fv.ToString() of the referenced object

		// Array / Json
		public SerializedTypeDescriptor elementType;

		// Array (recursive)
		public SerializedProxyField[] arrayElements;

		private static String PrimitiveToString( in PrimitivePayload v )
		{
			switch( v.type )
			{
				case StackType.Boolean: return v.b.ToString();
				case StackType.Sbyte:   return ((sbyte)v.l).ToString();
				case StackType.Byte:    return ((byte)v.e).ToString();
				case StackType.Short:   return ((short)v.l).ToString();
				case StackType.Ushort:  return ((ushort)v.e).ToString();
				case StackType.Int:     return ((int)v.l).ToString();
				case StackType.Uint:    return ((uint)v.e).ToString();
				case StackType.Long:    return v.l.ToString();
				case StackType.Ulong:   return v.e.ToString();
				case StackType.Float:   return v.f.ToString();
				case StackType.Double:  return v.d.ToString();
				default: throw new CilboxException( $"Unknown primitive StackType {v.type}" );
			}
		}

		private static PrimitivePayload PrimitiveFromString( String d, StackType st )
		{
			PrimitivePayload v = default;
			v.type = st;
			switch( st )
			{
				case StackType.Boolean: v.l = bool.Parse( d ) ? 1 : 0; break;
				case StackType.Sbyte:   v.l = sbyte.Parse( d );        break;
				case StackType.Byte:    v.e = byte.Parse( d );         break;
				case StackType.Short:   v.l = short.Parse( d );        break;
				case StackType.Ushort:  v.e = ushort.Parse( d );       break;
				case StackType.Int:     v.l = int.Parse( d );          break;
				case StackType.Uint:    v.e = uint.Parse( d );         break;
				case StackType.Long:    v.l = long.Parse( d );         break;
				case StackType.Ulong:   v.e = ulong.Parse( d );        break;
				case StackType.Float:   v.l = 0; v.f = float.Parse( d ); break;
				case StackType.Double:  v.d = double.Parse( d );       break;
				default: throw new CilboxException( $"Unknown primitive StackType {st}" );
			}
			return v;
		}

		// Mirrors CilboxProxy.SerializeThing. Empty fields emit ONLY {empty:"true"}.
		// Otherwise: [n], [miid], then type-specific keys in master's exact order.
		public Serializee ToSerializee()
		{
			Dictionary<String, Serializee> f = new Dictionary<String, Serializee>();

			if( (ProxyFieldType)fieldType == ProxyFieldType.Empty )
			{
				f["empty"] = new Serializee( "true" );
				return new Serializee( f );
			}

			if( fieldName != null )
				f["n"] = new Serializee( fieldName );
			if( matchingInstanceId >= 0 )
				f["miid"] = new Serializee( matchingInstanceId.ToString() );

			switch( (ProxyFieldType)fieldType )
			{
				case ProxyFieldType.String:
					f["d"] = new Serializee( data );
					f["t"] = new Serializee( "s" );
					break;
				case ProxyFieldType.Primitive:
					f["d"] = new Serializee( PrimitiveToString( primitiveValue ) );
					f["t"] = new Serializee( "e" + primitiveValue.type );
					break;
				case ProxyFieldType.CilboxRef:
					f["fo"] = new Serializee( fieldObjectIndex.ToString() );
					f["t"] = new Serializee( "cba" );
					f["or"] = new Serializee( objectRefName );
					break;
				case ProxyFieldType.ObjectRef:
					f["fo"] = new Serializee( fieldObjectIndex.ToString() );
					f["t"] = new Serializee( "obj" );
					f["or"] = new Serializee( objectRefName );
					break;
				case ProxyFieldType.Array:
					f["t"] = new Serializee( "a" );
					f["at"] = elementType.ToSerializee();
					f["al"] = new Serializee( arrayElements.Length.ToString() );
					Serializee[] ad = new Serializee[arrayElements.Length];
					for( int i = 0; i < arrayElements.Length; i++ )
						ad[i] = arrayElements[i].ToSerializee();
					f["ad"] = new Serializee( ad );
					break;
				case ProxyFieldType.Json:
					f["t"] = new Serializee( "j" );
					f["d"] = new Serializee( data );
					f["at"] = elementType.ToSerializee();
					break;
			}
			return new Serializee( f );
		}

		public static SerializedProxyField FromSerializee( Serializee s )
		{
			Dictionary<String, Serializee> m = s.AsMap();
			SerializedProxyField f = new SerializedProxyField();
			f.matchingInstanceId = -1;

			if( m.ContainsKey( "empty" ) )
			{
				f.fieldType = (byte)ProxyFieldType.Empty;
				return f;
			}

			if( m.TryGetValue( "n", out Serializee nS ) )
				f.fieldName = nS.AsString();
			if( m.TryGetValue( "miid", out Serializee miidS ) )
				f.matchingInstanceId = Int32.Parse( miidS.AsString() );

			String t = m["t"].AsString();
			if( t == "s" )
			{
				f.fieldType = (byte)ProxyFieldType.String;
				f.data = m["d"].AsString();
			}
			else if( t == "cba" )
			{
				f.fieldType = (byte)ProxyFieldType.CilboxRef;
				f.fieldObjectIndex = Int32.Parse( m["fo"].AsString() );
				f.objectRefName = m["or"].AsString();
				f.objectRefIsNull = f.objectRefName == "null";
			}
			else if( t == "obj" )
			{
				f.fieldType = (byte)ProxyFieldType.ObjectRef;
				f.fieldObjectIndex = Int32.Parse( m["fo"].AsString() );
				f.objectRefName = m["or"].AsString();
				f.objectRefIsNull = f.objectRefName == "null";
			}
			else if( t == "a" )
			{
				f.fieldType = (byte)ProxyFieldType.Array;
				f.elementType = SerializedTypeDescriptor.FromSerializee( m["at"] );
				Serializee[] ad = m["ad"].AsArray();
				f.arrayElements = new SerializedProxyField[ad.Length];
				for( int i = 0; i < ad.Length; i++ )
					f.arrayElements[i] = FromSerializee( ad[i] );
			}
			else if( t == "j" )
			{
				f.fieldType = (byte)ProxyFieldType.Json;
				f.data = m["d"].AsString();
				f.elementType = SerializedTypeDescriptor.FromSerializee( m["at"] );
			}
			else if( t.Length > 0 && t[0] == 'e' )
			{
				f.fieldType = (byte)ProxyFieldType.Primitive;
				StackType st = (StackType)Enum.Parse( typeof(StackType), t.Substring(1) );
				f.primitiveValue = PrimitiveFromString( m["d"].AsString(), st );
			}
			return f;
		}
	}

	public class SerializedProxy
	{
		public SerializedProxyField[] fields;

		// Root is a List of per-field Maps, base64-encoded — identical to
		// master's serializedObjectData.
		public string SerializeString()
		{
			Serializee[] arr = new Serializee[fields.Length];
			for( int i = 0; i < fields.Length; i++ )
				arr[i] = fields[i].ToSerializee();
			return Convert.ToBase64String( new Serializee( arr ).DumpAsMemory().ToArray() );
		}

		public static SerializedProxy DeserializeString( string base64 )
		{
			SerializedProxy p = new SerializedProxy();
			Serializee[] arr = new Serializee( Convert.FromBase64String( base64 ), Serializee.ElementType.Map ).AsArray();
			p.fields = new SerializedProxyField[arr.Length];
			for( int i = 0; i < arr.Length; i++ )
				p.fields[i] = SerializedProxyField.FromSerializee( arr[i] );
			return p;
		}
	}
}
