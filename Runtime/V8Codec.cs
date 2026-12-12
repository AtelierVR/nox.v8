using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Nox.V8.Runtime {
	/// <summary>
	/// Sérialisation binaire (miroir de <c>Native~/src/codec.rs</c>) d'un arbre <see cref="V8Value"/>.
	/// Aucune conversion de type ici : la classification est faite par <see cref="V8Value.From"/>.
	/// Peu de tags (9) : les primitives + Array + Object (porté par un nom de classe).
	/// <para>Format : 0x00 Undefined, 0x01 Null, 0x02 Bool, 0x03 Number(f64), 0x04 String,
	/// 0x05 BigInt, 0x06 Symbol, 0x07 Array, 0x08 Object(classe + entrées), 0x09 Function.
	/// Tout est little-endian.</para>
	/// <para>L'encodage écrit dans un buffer loué à <see cref="ArrayPool{T}"/> et la lecture découpe un
	/// <see cref="ReadOnlySpan{T}"/> : plus de <c>MemoryStream</c>, de <c>BinaryWriter</c> ni de tableau
	/// intermédiaire dans <c>Encoding.GetBytes</c> sur le chemin d'un appel hôte.</para>
	/// </summary>
	public static class V8Codec {
		private const byte TAG_UNDEFINED = 0x00;
		private const byte TAG_NULL      = 0x01;
		private const byte TAG_BOOL      = 0x02;
		private const byte TAG_NUMBER    = 0x03;
		private const byte TAG_STRING    = 0x04;
		private const byte TAG_BIG_INT   = 0x05;
		private const byte TAG_SYMBOL    = 0x06;
		private const byte TAG_ARRAY     = 0x07;
		private const byte TAG_OBJECT    = 0x08;
		private const byte TAG_FUNCTION  = 0x09;

		/// <summary>Taille du buffer loué pour un encodage (couramment suffisant, aucun redimensionnement).</summary>
		private const int INITIAL_CAPACITY = 1024;

		/// <summary>Nombre maximal d'éléments lus pour une collection (protection contre un flux corrompu).</summary>
		private const int MAX_ITEMS = 100_000;

		/// <summary>Convertit <paramref name="value"/> puis l'encode.</summary>
		public static byte[] Encode(object value, IV8Promise binder = null) {
			Encode(value, binder, out var buffer, out var length);
			try {
				return buffer.AsSpan(0, length).ToArray();
			} finally {
				ArrayPool<byte>.Shared.Return(buffer);
			}
		}

		/// <summary>Encode un tableau d'arguments (toujours un tableau, même vide).</summary>
		public static byte[] EncodeArgs(object[] args, IV8Promise binder = null) {
			EncodeArgs(args, binder, out var buffer, out var length);
			try {
				return buffer.AsSpan(0, length).ToArray();
			} finally {
				ArrayPool<byte>.Shared.Return(buffer);
			}
		}

		/// <summary>
		/// Encode un tableau d'arguments dans un buffer loué rendu à l'appelant avec sa longueur utile :
		/// le natif lit la tranche telle quelle, ce qui évite la copie de <c>Span.ToArray</c> (un
		/// <c>byte[]</c> alloué par appel). L'appelant rend <paramref name="buffer"/> au pool.
		/// <para>Les éléments sont écrits un par un : construire d'abord le <see cref="V8Value"/> du
		/// tableau allouait une <c>List</c> et un objet de plus par appel.</para>
		/// </summary>
		public static void EncodeArgs(object[] args, IV8Promise binder, out byte[] buffer, out int length) {
			var count = args?.Length ?? 0;

			buffer = ArrayPool<byte>.Shared.Rent(INITIAL_CAPACITY);
			length = 0;
			Ensure(ref buffer, length, 5);
			buffer[length++] = TAG_ARRAY;
			BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(length), (uint)count);
			length += 4;

			for (var i = 0; i < count; i++)
				WriteObject(ref buffer, ref length, args[i], binder, 0, Seen());
		}

		/// <summary>
		/// Encode une valeur .NET quelconque en écrivant directement ses octets : aucun
		/// <see cref="V8Value"/> intermédiaire, donc plus une allocation par nombre, par booléen et par objet.
		/// <para>Le buffer vient du pool et la longueur utile est rendue à l'appelant, qui le rend au pool.</para>
		/// </summary>
		public static void Encode(object value, IV8Promise binder, out byte[] buffer, out int length) {
			buffer = ArrayPool<byte>.Shared.Rent(INITIAL_CAPACITY);
			length = 0;

			var seen = Seen();
			if (s_nesting++ == 0)
				seen.Clear();

			try {
				WriteObject(ref buffer, ref length, value, binder, 0, seen);
			} finally {
				if (--s_nesting == 0)
					seen.Clear();
			}
		}

		[ThreadStatic] private static HashSet<object> s_seen;
		[ThreadStatic] private static int s_nesting;

		private const int MAX_VALUE_DEPTH = 24;

		private static HashSet<object> Seen()
			=> s_seen ??= new HashSet<object>(V8Value.ReferenceComparer.Instance);

		private static void WriteObject(
			ref byte[] buffer,
			ref int pos,
			object value,
			IV8Promise binder,
			int depth,
			HashSet<object> seen
		) {
			if (value is V8Value encoded) {
				Write(ref buffer, ref pos, encoded);
				return;
			}

			if (depth > MAX_VALUE_DEPTH) {
				WriteTag(ref buffer, ref pos, TAG_NULL);
				return;
			}

			switch (value) {
				case null:
					WriteTag(ref buffer, ref pos, TAG_NULL);
					return;
				case bool boolean:
					WriteTag(ref buffer, ref pos, TAG_BOOL);
					Ensure(ref buffer, pos, 1);
					buffer[pos++] = boolean ? (byte)1 : (byte)0;
					return;
				case string text:
					WriteTag(ref buffer, ref pos, TAG_STRING);
					WriteString(ref buffer, ref pos, text);
					return;
				case char character:
					WriteTag(ref buffer, ref pos, TAG_STRING);
					WriteString(ref buffer, ref pos, character.ToString());
					return;
				case sbyte number:
					WriteNumber(ref buffer, ref pos, number);
					return;
				case byte number:
					WriteNumber(ref buffer, ref pos, number);
					return;
				case short number:
					WriteNumber(ref buffer, ref pos, number);
					return;
				case ushort number:
					WriteNumber(ref buffer, ref pos, number);
					return;
				case int number:
					WriteNumber(ref buffer, ref pos, number);
					return;
				case uint number:
					WriteNumber(ref buffer, ref pos, number);
					return;
				case long number:
					WriteNumber(ref buffer, ref pos, number);
					return;
				case ulong number:
					WriteNumber(ref buffer, ref pos, number);
					return;
				case float number:
					WriteNumber(ref buffer, ref pos, number);
					return;
				case double number:
					WriteNumber(ref buffer, ref pos, number);
					return;
				case decimal number:
					WriteNumber(ref buffer, ref pos, (double)number);
					return;
			}

			var type = value.GetType();

			if (type.IsEnum) {
				WriteNumber(ref buffer, ref pos, Convert.ToDouble(Convert.ToInt64(value)));
				return;
			}

			if (value is DateTime dateTime) {
				BeginObject(ref buffer, ref pos, V8Value.DateClassName, out var countAt);
				WriteString(ref buffer, ref pos, "time");
				WriteNumber(ref buffer, ref pos, new DateTimeOffset(dateTime.ToUniversalTime()).ToUnixTimeMilliseconds());
				PatchCount(buffer, countAt, 1);
				return;
			}

			if (value is DateTimeOffset dateTimeOffset) {
				BeginObject(ref buffer, ref pos, V8Value.DateClassName, out var countAt);
				WriteString(ref buffer, ref pos, "time");
				WriteNumber(ref buffer, ref pos, dateTimeOffset.ToUnixTimeMilliseconds());
				PatchCount(buffer, countAt, 1);
				return;
			}

			if (value is BigInteger bigInteger) {
				WriteTag(ref buffer, ref pos, TAG_BIG_INT);
				WriteString(ref buffer, ref pos, bigInteger.ToString(CultureInfo.InvariantCulture));
				return;
			}

			if (value is Guid || value is TimeSpan) {
				WriteTag(ref buffer, ref pos, TAG_STRING);
				WriteString(ref buffer, ref pos, value.ToString());
				return;
			}

			if (value is Exception exception) {
				BeginObject(ref buffer, ref pos, V8Value.ErrorClassName, out var countAt);
				WriteString(ref buffer, ref pos, "name");
				WriteObject(ref buffer, ref pos, exception.GetType().Name, binder, depth + 1, seen);
				WriteString(ref buffer, ref pos, "message");
				WriteObject(ref buffer, ref pos, exception.Message ?? string.Empty, binder, depth + 1, seen);
				WriteString(ref buffer, ref pos, "stack");
				WriteObject(ref buffer, ref pos, exception.StackTrace, binder, depth + 1, seen);
				PatchCount(buffer, countAt, 3);
				return;
			}

			if (value is JToken token) {
				WriteToken(ref buffer, ref pos, token, binder, depth, seen);
				return;
			}

			if (binder != null && binder.TryBind(value, out var promiseId)) {
				BeginObject(ref buffer, ref pos, V8Value.PromiseClassName, out var countAt);
				WriteString(ref buffer, ref pos, "id");
				WriteNumber(ref buffer, ref pos, promiseId);
				PatchCount(buffer, countAt, 1);
				return;
			}

			var isReference = !type.IsValueType;
			if (isReference && !seen.Add(value)) {
				WriteTag(ref buffer, ref pos, TAG_NULL);
				return;
			}

			try {
				if (value is IDictionary<string, object> stringDictionary) {
					BeginObject(ref buffer, ref pos, string.Empty, out var countAt);
					var count = 0;
					foreach (var pair in stringDictionary) {
						if (count >= MAX_ITEMS)
							break;
						WriteString(ref buffer, ref pos, pair.Key);
						WriteObject(ref buffer, ref pos, pair.Value, binder, depth + 1, seen);
						count++;
					}
					PatchCount(buffer, countAt, count);
					return;
				}

				if (value is IDictionary dictionary) {
					BeginObject(ref buffer, ref pos, string.Empty, out var countAt);
					var count = 0;
					foreach (DictionaryEntry entry in dictionary) {
						if (count >= MAX_ITEMS)
							break;
						WriteString(ref buffer, ref pos, entry.Key == null ? string.Empty : entry.Key.ToString());
						WriteObject(ref buffer, ref pos, entry.Value, binder, depth + 1, seen);
						count++;
					}
					PatchCount(buffer, countAt, count);
					return;
				}

				if (value is IEnumerable enumerable) {
					BeginArray(ref buffer, ref pos, out var countAt);
					var count = 0;
					foreach (var item in enumerable) {
						if (count >= MAX_ITEMS)
							break;
						WriteObject(ref buffer, ref pos, item, binder, depth + 1, seen);
						count++;
					}
					PatchCount(buffer, countAt, count);
					return;
				}

				WriteReflective(ref buffer, ref pos, value, type, binder, depth, seen);
			} finally {
				if (isReference)
					seen.Remove(value);
			}
		}

		private static void WriteToken(
			ref byte[] buffer,
			ref int pos,
			JToken token,
			IV8Promise binder,
			int depth,
			HashSet<object> seen
		) {
			switch (token) {
				case JObject jobject: {
					BeginObject(ref buffer, ref pos, string.Empty, out var countAt);
					var count = 0;
					foreach (var property in jobject.Properties()) {
						if (count >= MAX_ITEMS)
							break;
						WriteString(ref buffer, ref pos, property.Name);
						WriteObject(ref buffer, ref pos, property.Value, binder, depth + 1, seen);
						count++;
					}
					PatchCount(buffer, countAt, count);
					return;
				}
				case JArray jarray: {
					BeginArray(ref buffer, ref pos, out var countAt);
					var count = 0;
					foreach (var item in jarray) {
						if (count >= MAX_ITEMS)
							break;
						WriteObject(ref buffer, ref pos, item, binder, depth + 1, seen);
						count++;
					}
					PatchCount(buffer, countAt, count);
					return;
				}
				case JValue jvalue:
					WriteObject(ref buffer, ref pos, jvalue.Value, binder, depth, seen);
					return;
				default:
					WriteTag(ref buffer, ref pos, TAG_NULL);
					return;
			}
		}

		private static void WriteReflective(
			ref byte[] buffer,
			ref int pos,
			object instance,
			Type type,
			IV8Promise binder,
			int depth,
			HashSet<object> seen
		) {
			const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;

			BeginObject(ref buffer, ref pos, type.Name, out var countAt);
			var count = 0;

			foreach (var field in type.GetFields(flags)) {
				if (count >= MAX_ITEMS)
					break;

				var start = pos;
				try {
					WriteString(ref buffer, ref pos, field.Name);
					WriteObject(ref buffer, ref pos, field.GetValue(instance), binder, depth + 1, seen);
					count++;
				} catch {
					pos = start;
				}
			}

			if (!type.IsValueType) {
				foreach (var property in type.GetProperties(flags)) {
					if (count >= MAX_ITEMS)
						break;
					if (!property.CanRead || property.GetIndexParameters().Length > 0)
						continue;

					var start = pos;
					try {
						WriteString(ref buffer, ref pos, property.Name);
						WriteObject(ref buffer, ref pos, property.GetValue(instance), binder, depth + 1, seen);
						count++;
					} catch {
						pos = start;
					}
				}
			}

			PatchCount(buffer, countAt, count);
		}

		private static void WriteNumber(ref byte[] buffer, ref int pos, double number) {
			Ensure(ref buffer, pos, 9);
			buffer[pos++] = TAG_NUMBER;
			BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(pos), BitConverter.DoubleToInt64Bits(number));
			pos += 8;
		}

		private static void BeginObject(ref byte[] buffer, ref int pos, string className, out int countAt) {
			WriteTag(ref buffer, ref pos, TAG_OBJECT);
			WriteString(ref buffer, ref pos, className);
			Ensure(ref buffer, pos, 4);
			countAt = pos;
			pos += 4;
		}

		private static void BeginArray(ref byte[] buffer, ref int pos, out int countAt) {
			WriteTag(ref buffer, ref pos, TAG_ARRAY);
			Ensure(ref buffer, pos, 4);
			countAt = pos;
			pos += 4;
		}

		private static void PatchCount(byte[] buffer, int countAt, int count)
			=> BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(countAt), (uint)count);

		/// <summary>
		/// Encode un tableau d'un seul nombre (tick, index) directement en octets : ni
		/// <see cref="V8Value"/> ni boxe de la valeur.
		/// </summary>
		public static void EncodeSingleNumberArgument(double number, out byte[] buffer, out int length) {			buffer = ArrayPool<byte>.Shared.Rent(16);
			length = 0;
			Ensure(ref buffer, length, 14);
			buffer[length++] = TAG_ARRAY;
			BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(length), 1u);
			length += 4;
			buffer[length++] = TAG_NUMBER;
			BinaryPrimitives.WriteInt64LittleEndian(
				buffer.AsSpan(length),
				BitConverter.DoubleToInt64Bits(number)
			);
			length += 8;
		}

		/// <summary>Encode un arbre <see cref="V8Value"/> tel quel.</summary>
		public static byte[] Encode(V8Value value) {
			var buffer = ArrayPool<byte>.Shared.Rent(INITIAL_CAPACITY);
			try {
				var pos = 0;
				Write(ref buffer, ref pos, value ?? V8Value.Null);
				return buffer.AsSpan(0, pos).ToArray();
			} finally {
				ArrayPool<byte>.Shared.Return(buffer);
			}
		}

		/// <summary>
		/// Même encodage sans la copie finale : le buffer (loué au pool) et sa longueur utile sont rendus
		/// à l'appelant, qui le rend lui-même. Un export réécrit à chaque frame ne doit pas allouer un
		/// tableau de plus.
		/// </summary>
		public static void Encode(V8Value value, out byte[] buffer, out int length) {
			buffer = ArrayPool<byte>.Shared.Rent(INITIAL_CAPACITY);
			length = 0;
			Write(ref buffer, ref length, value ?? V8Value.Null);
		}

		private static void Write(ref byte[] buffer, ref int pos, V8Value value) {
			if (value == null) {
				WriteTag(ref buffer, ref pos, TAG_NULL);
				return;
			}

			switch (value.Kind) {
				case V8ValueKind.Undefined:
					WriteTag(ref buffer, ref pos, TAG_UNDEFINED);
					return;
				case V8ValueKind.Null:
					WriteTag(ref buffer, ref pos, TAG_NULL);
					return;
				case V8ValueKind.Boolean:
					Ensure(ref buffer, pos, 2);
					buffer[pos++] = TAG_BOOL;
					buffer[pos++] = value.Boolean ? (byte)1 : (byte)0;
					return;
				case V8ValueKind.Number:
					Ensure(ref buffer, pos, 9);
					buffer[pos++] = TAG_NUMBER;
					BinaryPrimitives.WriteInt64LittleEndian(
						buffer.AsSpan(pos),
						BitConverter.DoubleToInt64Bits(value.Number)
					);
					pos += 8;
					return;
				case V8ValueKind.String:
					WriteTag(ref buffer, ref pos, TAG_STRING);
					WriteString(ref buffer, ref pos, value.Text);
					return;
				case V8ValueKind.BigInt:
					WriteTag(ref buffer, ref pos, TAG_BIG_INT);
					WriteString(ref buffer, ref pos, value.Text);
					return;
				case V8ValueKind.Symbol:
					WriteTag(ref buffer, ref pos, TAG_SYMBOL);
					WriteString(ref buffer, ref pos, value.Text);
					return;
				case V8ValueKind.Function:
					Ensure(ref buffer, pos, 9);
					buffer[pos++] = TAG_FUNCTION;
					BinaryPrimitives.WriteUInt64LittleEndian(
						buffer.AsSpan(pos),
						value.Handle
					);
					pos += 8;
					return;
				case V8ValueKind.Array: {
					var items = value.Items;
					var count = items?.Count ?? 0;
					Ensure(ref buffer, pos, 5);
					buffer[pos++] = TAG_ARRAY;
					BinaryPrimitives.WriteUInt32LittleEndian(
						buffer.AsSpan(pos),
						(uint)count
					);
					pos += 4;
					for (var i = 0; i < count; i++)
						Write(ref buffer, ref pos, items[i]);
					return;
				}
				case V8ValueKind.Object: {
					var entries = value.Entries;
					var count   = entries?.Count ?? 0;
					WriteTag(ref buffer, ref pos, TAG_OBJECT);
					WriteString(ref buffer, ref pos, value.ClassName);
					Ensure(ref buffer, pos, 4);
					BinaryPrimitives.WriteUInt32LittleEndian(
						buffer.AsSpan(pos),
						(uint)count
					);
					pos += 4;
					for (var i = 0; i < count; i++) {
						WriteString(ref buffer, ref pos, entries[i].Key);
						Write(ref buffer, ref pos, entries[i].Value);
					}
					return;
				}
				default:
					WriteTag(ref buffer, ref pos, TAG_NULL);
					return;
			}
		}

		private static void WriteTag(ref byte[] buffer, ref int pos, byte tag) {
			Ensure(ref buffer, pos, 1);
			buffer[pos++] = tag;
		}

		private static void WriteString(ref byte[] buffer, ref int pos, string text) {
			text ??= string.Empty;

			var bytes = Utf8(text);
			Ensure(ref buffer, pos, 4 + bytes.Length);
			BinaryPrimitives.WriteUInt32LittleEndian(
				buffer.AsSpan(pos),
				(uint)bytes.Length
			);
			pos += 4;
			if (bytes.Length == 0)
				return;

			Buffer.BlockCopy(bytes, 0, buffer, pos, bytes.Length);
			pos += bytes.Length;
		}

		/// <summary>Même chaîne qu'à la frame précédente (noms de propriétés, clés) : les octets sont réutilisés.</summary>
		private static byte[] Utf8(string text) {
			var cache = s_utf8 ??= new Dictionary<string, byte[]>(StringComparer.Ordinal);
			if (cache.TryGetValue(text, out var bytes))
				return bytes;

			if (cache.Count >= 4096)
				cache.Clear();

			bytes = Encoding.UTF8.GetBytes(text);
			cache[text] = bytes;
			return bytes;
		}

		[ThreadStatic] private static Dictionary<string, byte[]> s_utf8;

		/// <summary>Garantit <paramref name="size"/> octets libres ; le buffer plus grand vient du pool.</summary>
		private static void Ensure(ref byte[] buffer, int pos, int size) {
			if (pos + size <= buffer.Length)
				return;

			var bigger = ArrayPool<byte>.Shared.Rent(Math.Max(buffer.Length * 2, pos + size));
			Buffer.BlockCopy(buffer, 0, bigger, 0, pos);
			ArrayPool<byte>.Shared.Return(buffer);
			buffer = bigger;
		}

		public static V8Value Decode(byte[] data) {
			if (data == null || data.Length == 0)
				return V8Value.Undefined;

			ReadOnlySpan<byte> buffer = data;
			return ReadValue(ref buffer, 0);
		}

		/// <summary>Décode une tranche d'un buffer (réception native), sans copie de la charge.</summary>
		public static V8Value Decode(byte[] data, int offset, int length) {
			if (data == null || length <= 0 || offset < 0 || offset + length > data.Length)
				return V8Value.Undefined;

			if (offset == 0 && length == data.Length)
				return Decode(data);

			var buffer = new ReadOnlySpan<byte>(data, offset, length);
			return ReadValue(ref buffer, 0);
		}

		private static V8Value ReadValue(ref ReadOnlySpan<byte> buffer, int depth) {
			if (depth > 64 || buffer.Length == 0)
				return V8Value.Undefined;

			var tag = buffer[0];
			buffer = buffer.Slice(1);

			switch (tag) {
				case TAG_UNDEFINED:
					return V8Value.Undefined;
				case TAG_NULL:
					return V8Value.Null;
				case TAG_BOOL:
					return V8Value.BooleanValue(ReadByte(ref buffer) != 0);
				case TAG_NUMBER:
					return V8Value.NumberValue(ReadDouble(ref buffer));
				case TAG_STRING:
					return V8Value.StringValue(ReadString(ref buffer));
				case TAG_BIG_INT:
					return V8Value.BigIntValue(ReadString(ref buffer));
				case TAG_SYMBOL:
					return V8Value.SymbolValue(ReadString(ref buffer));
				case TAG_FUNCTION:
					return V8Value.FunctionValue(ReadUInt64(ref buffer));
				case TAG_ARRAY: {
					var count = (int)Math.Min(ReadUInt32(ref buffer), MAX_ITEMS);
					var items = new List<V8Value>(count);
					for (var i = 0; i < count; i++)
						items.Add(ReadValue(ref buffer, depth + 1));
					return V8Value.ArrayValue(items);
				}
				case TAG_OBJECT: {
					var className = ReadString(ref buffer);
					var count     = (int)Math.Min(ReadUInt32(ref buffer), MAX_ITEMS);
					var entries   = new List<KeyValuePair<string, V8Value>>(count);
					for (var i = 0; i < count; i++) {
						var key = ReadString(ref buffer);
						entries.Add(new KeyValuePair<string, V8Value>(
							key,
							ReadValue(ref buffer, depth + 1)
						));
					}
					return V8Value.ClassObject(className, entries);
				}
				default:
					return V8Value.Undefined;
			}
		}

		private static byte ReadByte(ref ReadOnlySpan<byte> buffer) {
			if (buffer.Length < 1)
				return 0;

			var value = buffer[0];
			buffer = buffer.Slice(1);
			return value;
		}

		private static uint ReadUInt32(ref ReadOnlySpan<byte> buffer) {
			if (buffer.Length < 4) {
				buffer = default;
				return 0;
			}

			var value = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
			buffer = buffer.Slice(4);
			return value;
		}

		private static ulong ReadUInt64(ref ReadOnlySpan<byte> buffer) {
			if (buffer.Length < 8) {
				buffer = default;
				return 0;
			}

			var value = BinaryPrimitives.ReadUInt64LittleEndian(buffer);
			buffer = buffer.Slice(8);
			return value;
		}

		private static double ReadDouble(ref ReadOnlySpan<byte> buffer) {
			if (buffer.Length < 8) {
				buffer = default;
				return 0d;
			}

			var value = BitConverter.Int64BitsToDouble((long)BinaryPrimitives.ReadUInt64LittleEndian(buffer));
			buffer = buffer.Slice(8);
			return value;
		}

		private static string ReadString(ref ReadOnlySpan<byte> buffer) {
			var length = (int)ReadUInt32(ref buffer);
			if (length <= 0)
				return string.Empty;

			if (length >= buffer.Length) {
				var rest = Encoding.UTF8.GetString(buffer);
				buffer = default;
				return rest;
			}

			var text = Encoding.UTF8.GetString(buffer.Slice(0, length));
			buffer = buffer.Slice(length);
			return text;
		}
	}
}
