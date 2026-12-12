using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Nox.CCK.V8 {
	public sealed class V8ExportDeclaration {
		public string       Name;
		public string       DisplayName;
		public string       TypeName;
		public string       DefaultValue;
		public string       Description;
		public bool         IsEvent;
		public List<string> EventParams;

		/// <summary>Mot-clé de la déclaration (<c>let</c>, <c>var</c> ou <c>const</c>).</summary>
		public string       Keyword;

		/// <summary>Section title drawn above the field (<c>@header</c>).</summary>
		public string       Header;

		/// <summary>Foldout path (<c>@foldout Group</c> or <c>@foldout Group/Sub</c>); empty = root.</summary>
		public string       Foldout;
	}

	public static class V8ExportParser {
		private static readonly Regex _exportRegex = new(
			@"export\s+(let|var|const)\s+([A-Za-z_$][A-Za-z0-9_$]*)\s*(?:=\s*([^;]+?))?\s*;",
			RegexOptions.Multiline | RegexOptions.Compiled
		);

		private static readonly Regex _typeRegex = new(
			@"@type\s*\{([^}]+)\}",
			RegexOptions.Compiled
		);

		private static readonly Regex _nameRegex = new(
			@"@name\s+([^\r\n@]+?)(?=\s*@|\s*\*/|\s*$)",
			RegexOptions.Multiline | RegexOptions.Compiled
		);

		private static readonly Regex _headerRegex = new(
			@"@header\s+([^\r\n@]+?)(?=\s*@|\s*\*/|\s*$)",
			RegexOptions.Multiline | RegexOptions.Compiled
		);

		private static readonly Regex _foldoutRegex = new(
			@"@(?:foldout|sub)\s+([^\r\n@]+?)(?=\s*@|\s*\*/|\s*$)",
			RegexOptions.Multiline | RegexOptions.Compiled
		);

		private static readonly Regex _eventRegex = new(
			@"@event\b",
			RegexOptions.Compiled
		);

		private static readonly Regex _paramRegex = new(
			@"@param\s*\{([^}]+)\}\s*([A-Za-z_$][A-Za-z0-9_$]*)?",
			RegexOptions.Compiled
		);

		private static readonly Regex _descriptionRegex = new(
			@"^\s*\*\s*(.+)$",
			RegexOptions.Multiline | RegexOptions.Compiled
		);

		/// <summary><c>@export {Type} name [= default] [display]  [description]</c></summary>
		private static readonly Regex _docExportRegex = new(
			@"^@export\s*(?:\{([^}]*)\})?\s*([A-Za-z_$][A-Za-z0-9_$]*)(.*)$",
			RegexOptions.Compiled
		);

		/// <summary>Separates the inline display name from the description (two spaces or more).</summary>
		private static readonly Regex _tailSplitRegex = new(
			@"\s{2,}",
			RegexOptions.Compiled
		);

		private static readonly Regex _namedImportRegex = new(
			@"import\s+(?:[A-Za-z_$][A-Za-z0-9_$]*\s*,\s*)?\{([^}]*)\}\s*from\s*['""]([^'""]+)['""]",
			RegexOptions.Compiled
		);

		/// <summary>
		/// Exports read by a named import (<c>import { a, b as c } from "mod"</c>), as module / export
		/// pairs. A binding read through the default import is a live namespace, not a copy, so only the
		/// listed names need their value refreshed on the JavaScript side.
		/// </summary>
		public static HashSet<(string Module, string Name)> ParseNamedImports(string source) {
			var result = new HashSet<(string, string)>();
			if (string.IsNullOrEmpty(source))
				return result;

			foreach (Match match in _namedImportRegex.Matches(source)) {
				var module = match.Groups[2].Value.Trim();
				foreach (var raw in match.Groups[1].Value.Split(',')) {
					var member = raw.Trim();
					if (member.Length == 0)
						continue;

					var alias = member.IndexOf(" as ", StringComparison.Ordinal);
					if (alias > 0)
						member = member.Substring(0, alias).Trim();
					if (member.Length > 0)
						result.Add((module, member));
				}
			}

			return result;
		}

		public static List<V8ExportDeclaration> Parse(string source) {
			var result = new List<V8ExportDeclaration>();
			if (string.IsNullOrEmpty(source))
				return result;

			var    lines      = source.Split('\n');
			string pendingDoc     = null;
			string currentFoldout = null;

			for (var i = 0; i < lines.Length; i++) {
				var line = lines[i].Trim();

				if (line.StartsWith("/**")) {
					var doc = new System.Text.StringBuilder();
					doc.AppendLine(line);
					while (i + 1 < lines.Length && !lines[i].TrimEnd().EndsWith("*/")) {
						i++;
						doc.AppendLine(lines[i]);
					}
					pendingDoc = ParseDocExports(doc.ToString(), result, ref currentFoldout)
						? null
						: doc.ToString();
					continue;
				}

				var match = _exportRegex.Match(line);
				if (match.Success) {
					var keyword = match.Groups[1].Value;
					var name    = match.Groups[2].Value;
					if (name == "exports")
						continue;

					var defaultValue = match.Groups[3].Success
						? match.Groups[3].Value.Trim()
						: null;
					var typeName     = null as string;
					var displayName  = null as string;
					var description  = null as string;
					var isEvent      = false;
					var eventParams  = null as List<string>;
					var header       = null as string;
					var foldout      = currentFoldout;

					if (pendingDoc != null) {
						var typeMatch = _typeRegex.Match(pendingDoc);
						if (typeMatch.Success)
							typeName = typeMatch.Groups[1].Value.Trim();

						var nameMatch = _nameRegex.Match(pendingDoc);
						if (nameMatch.Success)
							displayName = nameMatch.Groups[1].Value.Trim().Trim('"', '\'');

						var headerMatch = _headerRegex.Match(pendingDoc);
						if (headerMatch.Success)
							header = headerMatch.Groups[1].Value.Trim().Trim('\"', '\'');

						// A @foldout sticks to the following exports until another @foldout (or `@foldout -` to close).
						var foldoutMatch = _foldoutRegex.Match(pendingDoc);
						if (foldoutMatch.Success) {
							var value = foldoutMatch.Groups[1].Value.Trim().Trim('\"', '\'');
							currentFoldout = value == "-" ? null : value;
							foldout        = currentFoldout;
						}

						isEvent = _eventRegex.IsMatch(pendingDoc);

						var paramMatches = _paramRegex.Matches(pendingDoc);
						if (paramMatches.Count > 0) {
							isEvent     = true;
							eventParams = new List<string>();
							foreach (Match pm in paramMatches)
								eventParams.Add(pm.Groups[1].Value.Trim());
						}

						var descLines = new List<string>();
						foreach (Match m in _descriptionRegex.Matches(pendingDoc)) {
							var text = m.Groups[1].Value.Trim();
							if (text.StartsWith("@")) continue;
							if (text == "/") continue;
							descLines.Add(text);
						}
						if (descLines.Count > 0)
							description = string.Join(" ", descLines);
					}

					AddDeclaration(result, new V8ExportDeclaration {
						Name         = name,
						Keyword      = keyword,
						DisplayName  = displayName,
						TypeName     = typeName,
						DefaultValue = defaultValue,
						Description  = description,
						IsEvent      = isEvent,
						EventParams  = eventParams,
						Header       = header,
						Foldout      = foldout,
					});
					pendingDoc = null;
					continue;
				}

				if (!string.IsNullOrEmpty(line) && !line.StartsWith("//"))
					pendingDoc = null;
			}

			return result;
		}

		/// <summary>
		/// Declarations carried by the doc tags, one per <c>@export</c> line:
		/// <code>
		/// @export {Type} name [= default] [display]  [description]
		/// @name display
		/// &lt;description&gt;
		/// @param {Type} display  [description]
		/// &lt;description&gt;
		/// </code>
		/// Returns <c>true</c> when the block declared at least one export (the block is then consumed and
		/// no longer applies to a following <c>export let</c> declaration).
		/// </summary>
		private static bool ParseDocExports(string doc, List<V8ExportDeclaration> result, ref string currentFoldout) {
			var foldout     = currentFoldout;
			var current     = null as V8ExportDeclaration;
			var description = new List<string>();
			var header      = null as string;
			var pendingName = null as string;
			var inParam     = false;
			var added       = false;

			foreach (var raw in doc.Split('\n')) {
				var text = DocText(raw);
				if (text.Length == 0)
					continue;

				var exportMatch = _docExportRegex.Match(text);
				if (exportMatch.Success) {
					AddDeclaration(result, Flush(current, description, header, foldout));
					if (current != null)
						added = true;

					ParseTail(
						exportMatch.Groups[3].Value,
						out var defaultValue,
						out var displayName,
						out var inlineDescription
					);
					var typeName = exportMatch.Groups[1].Success
						? exportMatch.Groups[1].Value.Trim()
						: null;
					var isEvent  = string.Equals(typeName, "event", StringComparison.OrdinalIgnoreCase);

					current = new V8ExportDeclaration {
						Name         = exportMatch.Groups[2].Value,
						Keyword      = "export",
						TypeName     = isEvent ? "UnityEvent" : typeName,
						DefaultValue = defaultValue,
						DisplayName  = displayName ?? pendingName,
						IsEvent      = isEvent,
					};
					pendingName = null;
					inParam     = false;
					if (!string.IsNullOrEmpty(inlineDescription))
						description.Add(inlineDescription);
					continue;
				}

				if (text.StartsWith("@name")) {
					var match = _nameRegex.Match(text);
					if (!match.Success)
						continue;
					var value = Clean(match.Groups[1].Value);
					if (current == null) {
						pendingName = value;
					} else if (!string.IsNullOrEmpty(value)) {
						current.DisplayName = value;
					}
					continue;
				}

				if (text.StartsWith("@header")) {
					var match = _headerRegex.Match(text);
					if (match.Success)
						header = Clean(match.Groups[1].Value);
					continue;
				}

				if (text.StartsWith("@foldout") || text.StartsWith("@sub")) {
					var match = _foldoutRegex.Match(text);
					if (match.Success) {
						var value = Clean(match.Groups[1].Value);
						foldout = value == "-" ? null : value;
						if (current != null)
							current.Foldout = foldout;
					}
					continue;
				}

				if (current == null)
					continue;

				var paramMatch = _paramRegex.Match(text);
				if (paramMatch.Success) {
					current.IsEvent    = true;
					current.EventParams ??= new List<string>();
					current.EventParams.Add(paramMatch.Groups[1].Value.Trim());
					inParam = true;
					continue;
				}

				if (text.StartsWith("@event")) {
					current.IsEvent = true;
					continue;
				}

				if (text.StartsWith("@"))
					continue;

				if (!inParam)
					description.Add(text);
			}

			AddDeclaration(result, Flush(current, description, header, foldout));
			if (current != null)
				added = true;

			currentFoldout = foldout;
			return added;
		}

		private static V8ExportDeclaration Flush(
			V8ExportDeclaration current,
			List<string> description,
			string header,
			string foldout
		) {
			if (current == null)
				return null;

			if (description.Count > 0)
				current.Description = string.Join(" ", description);
			current.Header  = header;
			current.Foldout = foldout;
			description.Clear();
			return current;
		}

		/// <summary>Merges a declaration with an already parsed one of the same name (doc + <c>export let</c>).</summary>
		private static void AddDeclaration(List<V8ExportDeclaration> result, V8ExportDeclaration declaration) {
			if (declaration == null || string.IsNullOrEmpty(declaration.Name))
				return;

			foreach (var existing in result) {
				if (!string.Equals(existing.Name, declaration.Name, StringComparison.Ordinal))
					continue;

				existing.TypeName     ??= declaration.TypeName;
				existing.DefaultValue ??= declaration.DefaultValue;
				existing.DisplayName  ??= declaration.DisplayName;
				existing.Description  ??= declaration.Description;
				existing.Header       ??= declaration.Header;
				existing.Foldout      ??= declaration.Foldout;
				existing.Keyword      ??= declaration.Keyword;
				existing.IsEvent      |= declaration.IsEvent;
				if (declaration.EventParams != null) {
					existing.EventParams ??= new List<string>();
					existing.EventParams.AddRange(declaration.EventParams);
				}
				return;
			}

			result.Add(declaration);
		}

		/// <summary>Strips the comment decoration (<c>/**</c>, <c>*</c>, <c>*/</c>) from one doc line.</summary>
		private static string DocText(string line) {
			var text = line.Trim();
			if (text.EndsWith("*/"))
				text = text.Substring(0, text.Length - 2).Trim();
			if (text.StartsWith("/**"))
				text = text.Substring(3);
			else if (text.StartsWith("/*"))
				text = text.Substring(2);
			text = text.Trim();
			if (text.StartsWith("*"))
				text = text.Substring(1).Trim();
			return text;
		}

		private static string Clean(string value)
			=> value?.Trim().Trim('\'', '"');

		/// <summary>
		/// Splits what follows the export name: <c>[= default] [display]  [description]</c>.
		/// Two spaces or more separate the inline display name from the description; a tail that starts
		/// with two spaces is a description only.
		/// </summary>
		private static void ParseTail(
			string tail,
			out string defaultValue,
			out string displayName,
			out string description
		) {
			defaultValue = null;
			displayName  = null;
			description  = null;
			if (string.IsNullOrEmpty(tail))
				return;

			var rest = tail;
			if (rest.TrimStart().StartsWith("=")) {
				var body  = rest.TrimStart().Substring(1);
				var split = _tailSplitRegex.Match(body);
				if (split.Success) {
					defaultValue = body.Substring(0, split.Index).Trim();
					description  = body.Substring(split.Index + split.Length).Trim();
				} else {
					defaultValue = body.Trim();
				}
				if (string.IsNullOrEmpty(description))
					description = null;
				return;
			}

			var leading = 0;
			while (leading < rest.Length && char.IsWhiteSpace(rest[leading]))
				leading++;

			var value = rest.Trim();
			if (value.Length == 0)
				return;

			if (leading >= 2) {
				description = value;
				return;
			}

			var parts = _tailSplitRegex.Split(value, 2);
			displayName = parts[0].Trim();
			if (parts.Length > 1)
				description = parts[1].Trim();
			if (displayName.Length == 0)
				displayName = null;
			if (string.IsNullOrEmpty(description))
				description = null;
		}

		public static Type ResolveType(string typeName, string defaultValue) {
			if (!string.IsNullOrEmpty(typeName)) {
				var t = ResolveTypeName(typeName);
				if (t != null) return t;
			}

			if (!string.IsNullOrEmpty(defaultValue) && defaultValue.Contains("UnityEvent"))
				return typeof(UnityEngine.Events.UnityEvent);

			if (string.IsNullOrEmpty(defaultValue))
				return typeof(string);

			var v = defaultValue.Trim();
			if (v == "null" || v == "undefined")
				return typeof(string);
			if (v.StartsWith("\"") || v.StartsWith("'"))
				return typeof(string);
			if (v == "true" || v == "false")
				return typeof(bool);
			if (v.StartsWith("["))
				return typeof(string).MakeArrayType();
			if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
				return typeof(int);
			if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
				return typeof(float);
			if (v.StartsWith("{"))
				return typeof(string);

			var dotted = v.Split('.')[0];
			var resolved = ResolveTypeName(dotted);
			return resolved ?? typeof(string);
		}

		public static object ParseDefaultValue(string defaultValue, Type type) {
			if (string.IsNullOrEmpty(defaultValue))
				return type != null && type.IsValueType ? Activator.CreateInstance(type) : null;

			var v = defaultValue.Trim();
			if (v == "null" || v == "undefined")
				return type != null && type.IsValueType ? Activator.CreateInstance(type) : null;

			try {
				if (type == typeof(string)) {
					if ((v.StartsWith("\"") && v.EndsWith("\"")) || (v.StartsWith("'") && v.EndsWith("'")))
						return v.Substring(1, v.Length - 2);
					return v;
				}
				if (type == typeof(bool))
					return v == "true";
				if (type == typeof(int))
					return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : 0;
				if (type == typeof(float))
					return float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 0f;
				if (type == typeof(double))
					return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0d;
				if (type != null && type.IsArray) {
					var elementType = type.GetElementType() ?? typeof(string);
					if (v.StartsWith("[") && v.EndsWith("]")) {
						var inner = v.Substring(1, v.Length - 2).Trim();
						if (string.IsNullOrEmpty(inner))
							return Array.CreateInstance(elementType, 0);
						var parts = inner.Split(',');
						var arr = Array.CreateInstance(elementType, parts.Length);
						for (var i = 0; i < parts.Length; i++)
							arr.SetValue(ParseDefaultValue(parts[i].Trim(), elementType), i);
						return arr;
					}
					return Array.CreateInstance(elementType, 0);
				}
				if (type != null && typeof(UnityEngine.Object).IsAssignableFrom(type))
					return null;
				return v;
			} catch {
				return type != null && type.IsValueType ? Activator.CreateInstance(type) : null;
			}
		}

		private static Type ResolveTypeName(string typeName) {
			if (string.IsNullOrEmpty(typeName))
				return null;

			var name = typeName.Trim();
			var isArray = name.EndsWith("[]");
			if (isArray)
				name = name.Substring(0, name.Length - 2).Trim();

			if (name.StartsWith("UnityEvent<") && name.EndsWith(">")) {
				var inner = name.Substring("UnityEvent<".Length, name.Length - "UnityEvent<".Length - 1);
				var argNames = SplitTopLevel(inner, ',');
				var argTypes = new Type[argNames.Count];
				for (var i = 0; i < argNames.Count; i++) {
					argTypes[i] = ResolveTypeName(argNames[i].Trim());
					if (argTypes[i] == null)
						return null;
				}
				var eventType = typeof(UnityEngine.Events.UnityEvent<>).MakeGenericType(argTypes[0]);
				if (argTypes.Length == 2)
					eventType = typeof(UnityEngine.Events.UnityEvent<,>).MakeGenericType(argTypes);
				else if (argTypes.Length == 3)
					eventType = typeof(UnityEngine.Events.UnityEvent<,,>).MakeGenericType(argTypes);
				else if (argTypes.Length == 4)
					eventType = typeof(UnityEngine.Events.UnityEvent<,,,>).MakeGenericType(argTypes);
				return isArray ? eventType.MakeArrayType() : eventType;
			}

			Type resolved = name switch {
				"string"  => typeof(string),
				"int"     => typeof(int),
				"integer" => typeof(int),
				"number"  => typeof(float),
				"float"   => typeof(float),
				"double"  => typeof(double),
				"bool"    => typeof(bool),
				"boolean" => typeof(bool),
				"any"     => typeof(string),
				"object"  => typeof(string),
				"UnityEvent" => typeof(UnityEngine.Events.UnityEvent),
				"event"      => typeof(UnityEngine.Events.UnityEvent),
				_         => ResolveByName(name),
			};

			if (resolved == null)
				return null;

			return isArray ? resolved.MakeArrayType() : resolved;
		}

		private static List<string> SplitTopLevel(string text, char separator) {
			var parts = new List<string>();
			var depth = 0;
			var start = 0;
			for (var i = 0; i < text.Length; i++) {
				var c = text[i];
				if (c == '<') depth++;
				else if (c == '>') depth--;
				else if (c == separator && depth == 0) {
					parts.Add(text.Substring(start, i - start));
					start = i + 1;
				}
			}
			parts.Add(text.Substring(start));
			return parts;
		}

		public static Type ResolveEventType(List<string> paramTypeNames) {
			if (paramTypeNames == null || paramTypeNames.Count == 0)
				return typeof(UnityEngine.Events.UnityEvent);

			var argTypes = new Type[paramTypeNames.Count];
			for (var i = 0; i < paramTypeNames.Count; i++) {
				argTypes[i] = ResolveTypeName(paramTypeNames[i]);
				if (argTypes[i] == null)
					return typeof(UnityEngine.Events.UnityEvent);
			}

			return argTypes.Length switch {
				1 => typeof(UnityEngine.Events.UnityEvent<>).MakeGenericType(argTypes),
				2 => typeof(UnityEngine.Events.UnityEvent<,>).MakeGenericType(argTypes),
				3 => typeof(UnityEngine.Events.UnityEvent<,,>).MakeGenericType(argTypes),
				4 => typeof(UnityEngine.Events.UnityEvent<,,,>).MakeGenericType(argTypes),
				_ => typeof(UnityEngine.Events.UnityEvent),
			};
		}

		public static object CreateUnityEvent(Type eventType) {
			if (eventType == null)
				return new UnityEngine.Events.UnityEvent();
			try {
				return Activator.CreateInstance(eventType);
			} catch {
				return new UnityEngine.Events.UnityEvent();
			}
		}

		private static Type ResolveByName(string name) {
			foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) {
				Type[] types;
				try { types = assembly.GetTypes(); } catch { continue; }
				foreach (var t in types) {
					if (t.Name == name && t.IsPublic)
						return t;
				}
			}
			return null;
		}

		private static readonly Regex ExportsObjectRegex = new(
			@"export\s+(?:let|var|const)\s+exports\s*=\s*\{",
			RegexOptions.Compiled);

		private static readonly Regex ExportsUsageRegex = new(
			@"\bexports\s*\.\s*([A-Za-z_$][A-Za-z0-9_$]*)",
			RegexOptions.Compiled);

		private static readonly Regex ExportsOptionalRegex = new(
			@"\bexports\s*\?\.\s*([A-Za-z_$][A-Za-z0-9_$]*)",
			RegexOptions.Compiled);

		public static string ConvertExportsObject(string source, out List<string> convertedNames) {
			convertedNames = new List<string>();
			if (string.IsNullOrEmpty(source))
				return source;

			var match = ExportsObjectRegex.Match(source);
			if (!match.Success)
				return source;

			var openBrace = match.Index + match.Length - 1;
			var closeBrace = FindMatchingBrace(source, openBrace);
			if (closeBrace < 0)
				return source;

			var body = source.Substring(openBrace + 1, closeBrace - openBrace - 1);
			var fields = ParseObjectFields(body);
			if (fields.Count == 0)
				return source;

			var replacement = new System.Text.StringBuilder();
			foreach (var field in fields) {
				if (!string.IsNullOrEmpty(field.Doc))
					replacement.Append(field.Doc).Append('\n');
				replacement.Append("export let ").Append(field.Name);
				if (!string.IsNullOrEmpty(field.Value))
					replacement.Append(" = ").Append(field.Value);
				replacement.Append(';');
				replacement.Append('\n');
				convertedNames.Add(field.Name);
			}

			var end = closeBrace + 1;
			if (end < source.Length && source[end] == ';')
				end++;

			var result = source.Substring(0, match.Index) + replacement.ToString().TrimEnd() + source.Substring(end);

			result = ExportsOptionalRegex.Replace(result, "$1");
			result = ExportsUsageRegex.Replace(result, "$1");

			return result;
		}

		private sealed class ObjectField {
			public string Name;
			public string Value;
			public string Doc;
		}

		private static int FindMatchingBrace(string source, int openIndex) {
			var depth = 0;
			var inString = false;
			var stringChar = '\0';
			var escaped = false;

			for (var i = openIndex; i < source.Length; i++) {
				var c = source[i];
				if (inString) {
					if (escaped) { escaped = false; continue; }
					if (c == '\\') { escaped = true; continue; }
					if (c == stringChar) inString = false;
					continue;
				}
				if (c == '"' || c == '\'' || c == '`') {
					inString = true;
					stringChar = c;
					continue;
				}
				if (c == '{') depth++;
				else if (c == '}') {
					depth--;
					if (depth == 0) return i;
				}
			}
			return -1;
		}

		private static List<ObjectField> ParseObjectFields(string body) {
			var fields = new List<ObjectField>();
			var lines = body.Split('\n');
			string pendingDoc = null;

			for (var i = 0; i < lines.Length; i++) {
				var raw = lines[i];
				var line = raw.Trim();

				if (line.StartsWith("/**")) {
					var doc = new System.Text.StringBuilder();
					doc.AppendLine(raw.TrimEnd());
					while (i + 1 < lines.Length && !lines[i].TrimEnd().EndsWith("*/")) {
						i++;
						doc.AppendLine(lines[i].TrimEnd());
					}
					pendingDoc = doc.ToString().TrimEnd();
					continue;
				}

				if (string.IsNullOrEmpty(line) || line == ",")
					continue;

				var colon = IndexOfTopLevelColon(line);
				if (colon < 0) {
					pendingDoc = null;
					continue;
				}

				var name = line.Substring(0, colon).Trim().Trim('"', '\'');
				var value = line.Substring(colon + 1).Trim();
				if (value.EndsWith(","))
					value = value.Substring(0, value.Length - 1).Trim();

				if (!Regex.IsMatch(name, @"^[A-Za-z_$][A-Za-z0-9_$]*$")) {
					pendingDoc = null;
					continue;
				}

				fields.Add(new ObjectField {
					Name  = name,
					Value = value,
					Doc   = pendingDoc,
				});
				pendingDoc = null;
			}

			return fields;
		}

		private static int IndexOfTopLevelColon(string line) {
			var depth = 0;
			var inString = false;
			var stringChar = '\0';
			var escaped = false;

			for (var i = 0; i < line.Length; i++) {
				var c = line[i];
				if (inString) {
					if (escaped) { escaped = false; continue; }
					if (c == '\\') { escaped = true; continue; }
					if (c == stringChar) inString = false;
					continue;
				}
				if (c == '"' || c == '\'' || c == '`') {
					inString = true;
					stringChar = c;
					continue;
				}
				if (c == '{' || c == '[' || c == '(') depth++;
				else if (c == '}' || c == ']' || c == ')') depth--;
				else if (c == ':' && depth == 0) return i;
			}
			return -1;
		}
	}
}
