using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Cilbox;

namespace TestCilbox
{
	// Round-trip and malformed-input tests for the binary serialization primitives.
	public static class BinarySerializationTests
	{
		// Runs on a worker so a regression to an endless loop shows up as "timeout" instead of hanging the run.
		static string Outcome( Action a )
		{
			Task t = Task.Run( a );
			try
			{
				return t.Wait( 5000 ) ? "ok" : "timeout";
			}
			catch( AggregateException e )
			{
				return e.InnerException.GetType().Name;
			}
		}

		static void Case( string name, string expected, Action a )
		{
			Validator.Set( "Binary " + name, Outcome( a ) );
			Validator.Validate( "Binary " + name, expected );
		}

		static void Check( string name, bool ok )
		{
			Validator.Set( "Binary " + name, ok ? "ok" : "mismatch" );
			Validator.Validate( "Binary " + name, "ok" );
		}

		// Builds [string pool][type pool] from raw values. Each entry is the flat list
		// asmIdx, typeIdx, genIdx, argCount, argIdx..., underIdx.
		static byte[] PoolBytes( string[] strings, params int[][] entries )
		{
			List<byte> b = new List<byte>();
			BinaryHelper.Write7BitEncodedInt( b, strings.Length + 1 );
			BinaryHelper.WriteString( b, "" );
			foreach( string s in strings )
				BinaryHelper.WriteString( b, s );
			BinaryHelper.Write7BitEncodedInt( b, entries.Length );
			foreach( int[] e in entries )
				foreach( int v in e )
					BinaryHelper.Write7BitEncodedInt( b, v );
			return b.ToArray();
		}

		static void ReadPools( byte[] bytes )
		{
			int pos = 0;
			string[] strings = BinaryHelper.ReadStringPool( bytes, ref pos );
			TypePoolEntry.ReadPool( bytes, ref pos, strings );
		}

		static readonly int[] Sentinel = { 0, 0, 0, 0, 0 };
		static readonly int[] Leaf = { 1, 2, 0, 0, 0 };

		public static void Run()
		{
			ExceptionHandlerRoundTrip();
			TypePoolRoundTrip();
			MalformedFields();
			MalformedPools();
		}

		static void ExceptionHandlerRoundTrip()
		{
			SerializedTypeDescriptor td = new SerializedTypeDescriptor { assemblyName = "mscorlib", typeName = "System.Exception" };
			SerializedExceptionHandler plain = new SerializedExceptionHandler { flags = 1, tryOffset = 2, tryLength = 3, handlerOffset = 4, handlerLength = 5 };
			SerializedExceptionHandler typed = new SerializedExceptionHandler { flags = 0, tryOffset = 10, tryLength = 20, handlerOffset = 30, handlerLength = 40, hasCatchType = true, catchType = td };

			WriteContext w = new WriteContext();
			plain.Write( w );
			typed.Write( w );

			ReadContext r = new ReadContext { buf = w.body.ToArray(), strings = w.poolOrder.ToArray(), types = w.typeOrder.ToArray() };
			SerializedExceptionHandler a = SerializedExceptionHandler.Read( ref r );
			SerializedExceptionHandler b = SerializedExceptionHandler.Read( ref r );

			Check( "ExceptionHandler plain round trip",
				a.flags == 1 && a.tryOffset == 2 && a.tryLength == 3 && a.handlerOffset == 4 && a.handlerLength == 5 &&
				!a.hasCatchType && a.catchType == null );
			Check( "ExceptionHandler catch type round trip",
				b.flags == 0 && b.tryOffset == 10 && b.tryLength == 20 && b.handlerOffset == 30 && b.handlerLength == 40 &&
				b.hasCatchType && b.catchType.assemblyName == "mscorlib" && b.catchType.typeName == "System.Exception" );
			Check( "ExceptionHandler consumes whole buffer", r.pos == r.buf.Length );
		}

		static void TypePoolRoundTrip()
		{
			SerializedTypeDescriptor intTd = new SerializedTypeDescriptor { assemblyName = "mscorlib", typeName = "System.Int32" };
			SerializedTypeDescriptor enumTd = new SerializedTypeDescriptor { assemblyName = "Game", typeName = "Game.Color", underlyingType = intTd };
			SerializedTypeDescriptor listTd = new SerializedTypeDescriptor
			{
				assemblyName = "mscorlib",
				typeName = "System.Collections.Generic.List",
				genericName = "System.Collections.Generic.List`1",
				genericArgs = new[] { enumTd },
			};

			WriteContext w = new WriteContext();
			int listIdx = w.InternType( listTd );

			// Lay the pools out the way the payload writer does: string pool, then type pool.
			List<byte> b = new List<byte>();
			BinaryHelper.Write7BitEncodedInt( b, w.poolOrder.Count );
			foreach( string s in w.poolOrder )
				BinaryHelper.WriteString( b, s ?? "" );
			BinaryHelper.Write7BitEncodedInt( b, w.typeOrder.Count );
			foreach( TypePoolEntry e in w.typePoolEntries )
				e.Write( b );
			byte[] bytes = b.ToArray();

			int pos = 0;
			string[] strings = BinaryHelper.ReadStringPool( bytes, ref pos );
			SerializedTypeDescriptor[] types = TypePoolEntry.ReadPool( bytes, ref pos, strings );

			Check( "TypePool sentinels", strings[0] == null && types[0] == null );
			Check( "TypePool count", types.Length == w.typeOrder.Count );
			Check( "TypePool consumes whole buffer", pos == bytes.Length );
			SerializedTypeDescriptor list = types[listIdx];
			Check( "TypePool generic round trip",
				list.IsGeneric && list.typeName == "System.Collections.Generic.List" && list.genericName == "System.Collections.Generic.List`1" &&
				list.genericArgs.Length == 1 && list.genericArgs[0].typeName == "Game.Color" );
			Check( "TypePool underlying type round trip",
				list.genericArgs[0].HasUnderlyingType && list.genericArgs[0].underlyingType.typeName == "System.Int32" &&
				list.genericArgs[0].underlyingType.assemblyName == "mscorlib" );
		}

		static void MalformedFields()
		{
			// token 1 with length -5: the field end points back at the token, which used to loop forever.
			Case( "negative field length", "CilboxException", () =>
			{
				ReadContext c = new ReadContext { buf = new byte[] { 1, 0xFB, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0 } };
				SerializedExceptionHandler.Read( ref c );
			} );
			Case( "field length past end of payload", "CilboxException", () =>
			{
				ReadContext c = new ReadContext { buf = new byte[] { 1, 0x10, 0, 0, 0, 0 } };
				SerializedExceptionHandler.Read( ref c );
			} );
			// T_Flags declared as 1 byte long, but the int32 reader needs 4.
			Case( "field payload overruns declared length", "CilboxException", () =>
			{
				ReadContext c = new ReadContext { buf = new byte[] { 1, 1, 0, 0, 0, 0xAA, 0xBB, 0xCC, 0xDD, 0 } };
				SerializedExceptionHandler.Read( ref c );
			} );
			Case( "struct without an end marker", "CilboxException", () =>
			{
				ReadContext c = new ReadContext { buf = new byte[] { 99, 1, 0, 0, 0, 0xAA } };
				SerializedExceptionHandler.Read( ref c );
			} );
			Case( "unknown field is skipped", "ok", () =>
			{
				ReadContext c = new ReadContext { buf = new byte[] { 99, 2, 0, 0, 0, 0xAA, 0xBB, 0 } };
				SerializedExceptionHandler.Read( ref c );
				if( c.pos != c.buf.Length ) throw new Exception( "not consumed" );
			} );

			Case( "overlong 7-bit int", "CilboxException", () =>
			{
				int pos = 0;
				BinaryHelper.Read7BitEncodedInt( new byte[] { 0x80, 0x80, 0x80, 0x80, 0x80, 0x00 }, ref pos );
			} );
			Case( "string length past end", "CilboxException", () =>
			{
				int pos = 0;
				BinaryHelper.ReadString( new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x07 }, ref pos );
			} );
			Case( "blob length past end", "CilboxException", () =>
			{
				int pos = 0;
				BinaryHelper.ReadBlob( new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x07 }, ref pos );
			} );
			Case( "array count past end", "CilboxException", () =>
			{
				ReadContext c = new ReadContext { buf = new byte[] { 0xFF, 0xFF, 0xFF, 0x7F } };
				BinaryHelper.ReadArray( ref c, ( ref ReadContext r ) => 0 );
			} );
			Case( "negative array count", "CilboxException", () =>
			{
				ReadContext c = new ReadContext { buf = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF } };
				BinaryHelper.ReadArray( ref c, ( ref ReadContext r ) => 0 );
			} );
			Case( "pooled string index out of range", "CilboxException", () =>
			{
				int pos = 0;
				BinaryHelper.ReadPooledString( new byte[] { 5 }, ref pos, new string[2] );
			} );

			Case( "array nesting at the limit", "ok", () => RecursiveArrays( BinaryHelper.MaxNestingDepth ) );
			Case( "array nesting past the limit", "CilboxException", () => RecursiveArrays( BinaryHelper.MaxNestingDepth + 1 ) );
			// Nested arrays cost only a few bytes per level; without a limit this overflows the stack.
			Case( "array nesting 100000 deep", "CilboxException", () => RecursiveArrays( 100000 ) );
		}

		// `levels` arrays that each hold one element, then an empty array.
		static void RecursiveArrays( int levels )
		{
			List<byte> b = new List<byte>();
			for( int i = 0; i < levels; i++ )
				b.AddRange( new byte[] { 1, 0, 0, 0 } );
			b.AddRange( new byte[] { 0, 0, 0, 0 } );

			BinaryHelper.ReadFunc<int> read = null;
			read = ( ref ReadContext r ) => { BinaryHelper.ReadArray( ref r, read ); return 0; };

			ReadContext c = new ReadContext { buf = b.ToArray() };
			BinaryHelper.ReadArray( ref c, read );
		}

		static void MalformedPools()
		{
			string[] two = { "a", "b" }; // string indices 1 and 2

			Case( "string pool count past end", "CilboxException", () =>
			{
				List<byte> b = new List<byte>();
				BinaryHelper.Write7BitEncodedInt( b, 1000000 );
				int pos = 0;
				BinaryHelper.ReadStringPool( b.ToArray(), ref pos );
			} );
			Case( "empty string pool", "CilboxException", () =>
			{
				int pos = 0;
				BinaryHelper.ReadStringPool( new byte[] { 0 }, ref pos );
			} );
			Case( "type pool count past end", "CilboxException", () =>
			{
				List<byte> b = new List<byte>( PoolBytes( two ) );
				b.RemoveAt( b.Count - 1 ); // drop the zero count
				BinaryHelper.Write7BitEncodedInt( b, 1000000 );
				ReadPools( b.ToArray() );
			} );
			Case( "empty type pool", "CilboxException", () => ReadPools( PoolBytes( two ) ) );
			Case( "type pool string index out of range", "CilboxException", () =>
				ReadPools( PoolBytes( two, Sentinel, new[] { 9, 2, 0, 0, 0 } ) ) );
			Case( "type pool child is a later entry", "CilboxException", () =>
				ReadPools( PoolBytes( two, Sentinel, new[] { 1, 2, 0, 1, 2, 0 }, Leaf ) ) );
			Case( "type pool child is itself", "CilboxException", () =>
				ReadPools( PoolBytes( two, Sentinel, new[] { 1, 2, 0, 1, 1, 0 } ) ) );
			Case( "type pool child is the sentinel", "CilboxException", () =>
				ReadPools( PoolBytes( two, Sentinel, new[] { 1, 2, 0, 1, 0, 0 } ) ) );
			Case( "type pool underlying type is a later entry", "CilboxException", () =>
				ReadPools( PoolBytes( two, Sentinel, new[] { 1, 2, 0, 0, 2 }, Leaf ) ) );
			Case( "type pool huge generic argument count", "CilboxException", () =>
				ReadPools( PoolBytes( two, Sentinel, new[] { 1, 2, 0, 2000, 0 } ) ) );

			// Entry k has two arguments that both point at entry k-1: tiny on the wire, 2^k types once expanded.
			Case( "type pool exponential expansion", "CilboxException", () =>
			{
				List<int[]> entries = new List<int[]> { Sentinel, Leaf };
				for( int k = 2; k < 60; k++ )
					entries.Add( new[] { 1, 2, 0, 2, k - 1, k - 1, 0 } );
				ReadPools( PoolBytes( two, entries.ToArray() ) );
			} );
			// A chain is cheap to expand but would overflow the stack of a recursive walker.
			Case( "type pool deep chain", "CilboxException", () =>
			{
				List<int[]> entries = new List<int[]> { Sentinel, Leaf };
				for( int k = 2; k < 5000; k++ )
					entries.Add( new[] { 1, 2, 0, 1, k - 1, 0 } );
				ReadPools( PoolBytes( two, entries.ToArray() ) );
			} );
			Case( "type pool realistic nesting", "ok", () =>
			{
				List<int[]> entries = new List<int[]> { Sentinel, Leaf };
				for( int k = 2; k < 10; k++ ) // expands to 2^9 - 1 = 511 types, under the cap
					entries.Add( new[] { 1, 2, 0, 2, k - 1, k - 1, 0 } );
				ReadPools( PoolBytes( two, entries.ToArray() ) );
			} );
		}
	}
}
