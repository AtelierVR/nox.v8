using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Nox.V8.Runtime {
	/// <summary>
	/// Shared JSON settings for everything sent to an isolate. Unity structs (<see cref="Vector3"/>, ...)
	/// expose derived properties (<c>normalized</c>, <c>magnitude</c>, ...) that Newtonsoft would walk
	/// forever ("Self referencing loop"), so they are written as plain objects instead.
	/// </summary>
	public static class V8Json {
		public static readonly JsonSerializerSettings Settings = new() {
			ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
			MaxDepth              = 32,
			Converters = {
				new Vector2Converter(),
				new Vector3Converter(),
				new Vector4Converter(),
				new QuaternionConverter(),
				new ColorConverter(),
				new Color32Converter(),
				new Vector2IntConverter(),
				new Vector3IntConverter(),
			},
		};

		public static string Serialize(object value)
			=> JsonConvert.SerializeObject(value, Settings);

		private abstract class WriteOnly<T> : JsonConverter<T> {
			public override T ReadJson(JsonReader reader, Type objectType, T existingValue, bool hasExistingValue, JsonSerializer serializer)
				=> Read(JObject.Load(reader));

			protected abstract T Read(JObject o);

			protected static float F(JObject o, string key)
				=> o.TryGetValue(key, StringComparison.OrdinalIgnoreCase, out var t) ? (float)t : 0f;
		}

		private sealed class Vector2Converter : WriteOnly<Vector2> {
			public override void WriteJson(JsonWriter w, Vector2 v, JsonSerializer s) {
				w.WriteStartObject();
				w.WritePropertyName("x"); w.WriteValue(v.x);
				w.WritePropertyName("y"); w.WriteValue(v.y);
				w.WriteEndObject();
			}
			protected override Vector2 Read(JObject o) => new(F(o, "x"), F(o, "y"));
		}

		private sealed class Vector3Converter : WriteOnly<Vector3> {
			public override void WriteJson(JsonWriter w, Vector3 v, JsonSerializer s) {
				w.WriteStartObject();
				w.WritePropertyName("x"); w.WriteValue(v.x);
				w.WritePropertyName("y"); w.WriteValue(v.y);
				w.WritePropertyName("z"); w.WriteValue(v.z);
				w.WriteEndObject();
			}
			protected override Vector3 Read(JObject o) => new(F(o, "x"), F(o, "y"), F(o, "z"));
		}

		private sealed class Vector4Converter : WriteOnly<Vector4> {
			public override void WriteJson(JsonWriter w, Vector4 v, JsonSerializer s) {
				w.WriteStartObject();
				w.WritePropertyName("x"); w.WriteValue(v.x);
				w.WritePropertyName("y"); w.WriteValue(v.y);
				w.WritePropertyName("z"); w.WriteValue(v.z);
				w.WritePropertyName("w"); w.WriteValue(v.w);
				w.WriteEndObject();
			}
			protected override Vector4 Read(JObject o) => new(F(o, "x"), F(o, "y"), F(o, "z"), F(o, "w"));
		}

		private sealed class QuaternionConverter : WriteOnly<Quaternion> {
			public override void WriteJson(JsonWriter w, Quaternion v, JsonSerializer s) {
				w.WriteStartObject();
				w.WritePropertyName("x"); w.WriteValue(v.x);
				w.WritePropertyName("y"); w.WriteValue(v.y);
				w.WritePropertyName("z"); w.WriteValue(v.z);
				w.WritePropertyName("w"); w.WriteValue(v.w);
				w.WriteEndObject();
			}
			protected override Quaternion Read(JObject o) => new(F(o, "x"), F(o, "y"), F(o, "z"), F(o, "w"));
		}

		private sealed class ColorConverter : WriteOnly<Color> {
			public override void WriteJson(JsonWriter w, Color v, JsonSerializer s) {
				w.WriteStartObject();
				w.WritePropertyName("r"); w.WriteValue(v.r);
				w.WritePropertyName("g"); w.WriteValue(v.g);
				w.WritePropertyName("b"); w.WriteValue(v.b);
				w.WritePropertyName("a"); w.WriteValue(v.a);
				w.WriteEndObject();
			}
			protected override Color Read(JObject o) => new(F(o, "r"), F(o, "g"), F(o, "b"), o.ContainsKey("a") ? F(o, "a") : 1f);
		}

		private sealed class Color32Converter : WriteOnly<Color32> {
			public override void WriteJson(JsonWriter w, Color32 v, JsonSerializer s) {
				w.WriteStartObject();
				w.WritePropertyName("r"); w.WriteValue((int)v.r);
				w.WritePropertyName("g"); w.WriteValue((int)v.g);
				w.WritePropertyName("b"); w.WriteValue((int)v.b);
				w.WritePropertyName("a"); w.WriteValue((int)v.a);
				w.WriteEndObject();
			}
			protected override Color32 Read(JObject o)
				=> new((byte)F(o, "r"), (byte)F(o, "g"), (byte)F(o, "b"), (byte)(o.ContainsKey("a") ? F(o, "a") : 255f));
		}

		private sealed class Vector2IntConverter : WriteOnly<Vector2Int> {
			public override void WriteJson(JsonWriter w, Vector2Int v, JsonSerializer s) {
				w.WriteStartObject();
				w.WritePropertyName("x"); w.WriteValue(v.x);
				w.WritePropertyName("y"); w.WriteValue(v.y);
				w.WriteEndObject();
			}
			protected override Vector2Int Read(JObject o) => new((int)F(o, "x"), (int)F(o, "y"));
		}

		private sealed class Vector3IntConverter : WriteOnly<Vector3Int> {
			public override void WriteJson(JsonWriter w, Vector3Int v, JsonSerializer s) {
				w.WriteStartObject();
				w.WritePropertyName("x"); w.WriteValue(v.x);
				w.WritePropertyName("y"); w.WriteValue(v.y);
				w.WritePropertyName("z"); w.WriteValue(v.z);
				w.WriteEndObject();
			}
			protected override Vector3Int Read(JObject o) => new((int)F(o, "x"), (int)F(o, "y"), (int)F(o, "z"));
		}
	}
}
