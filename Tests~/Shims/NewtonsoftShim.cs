using System.Collections;
using System.Collections.Generic;

namespace Newtonsoft.Json.Linq {
	public abstract class JToken {
	}

	public sealed class JProperty {
		public JProperty(string name, JToken value) {
			Name  = name;
			Value = value;
		}

		public string  Name  { get; }
		public JToken  Value { get; }
	}

	public sealed class JValue : JToken {
		public JValue(object value) => Value = value;

		public object Value { get; }
	}

	public sealed class JArray : JToken, IEnumerable<JToken> {
		private readonly List<JToken> _items = new();

		public int Count => _items.Count;

		public void Add(JToken token) => _items.Add(token);

		public IEnumerator<JToken> GetEnumerator() => _items.GetEnumerator();

		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
	}

	public sealed class JObject : JToken {
		private readonly List<JProperty> _properties = new();

		public int Count => _properties.Count;

		public void Add(string name, JToken value) => _properties.Add(new JProperty(name, value));

		public IEnumerable<JProperty> Properties() => _properties;
	}
}
