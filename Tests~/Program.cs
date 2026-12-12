using System;
using System.Collections.Generic;
using System.Linq;
using Nox.CCK.Scripting;
using Nox.V8.Runtime;

namespace Nox.V8.Tests {
	internal enum Sample {
		Zero = 0,
		Two  = 2,
	}

	internal sealed class Point {
		public string Name { get; set; }
		public int    X    { get; set; }
		public Point  Self { get; set; }
		public string Secret = "field";
	}

	internal static class Program {
		private static int _failures;

		private static int Main() {
			Run("codec round-trip keeps every kind", CodecRoundTrip);
			Run("host object kinds survive the codec", HostObjectKindsSurviveTheCodec);
			Run("V8Value.From conversions", FromConversions);
			Run("V8Value.ToManaged conversions", ToManagedConversions);
			Run("module binding end-to-end", ModuleBindingEndToEnd);
			Run("awaited host object keeps its methods", AwaitedHostObjectKeepsItsMethods);
			Run("converter surface matches the http module", ConverterSurfaceMatchesTheHttpModule);
			Run("console line formatting", ConsoleLineFormatting);
			Run("promise resolved later from another thread", PromiseResolvedLater);
			Run("nested promises resolved later from another thread", NestedPromisesResolvedLater);
			Run("only exported names are reachable", OnlyExportedNamesAreReachable);
			Run("a module value export changes between calls", ModuleValueExportChanges);
			Run("a live getter changes between reads", LiveGetterChanges);
			Run("named pro/next: frozen during a call, refreshed between calls", NamedPropertyExportIsFrozenDuringACall);
			Run("namespace pro/next: live during a call", NamespacePropertyIsLiveDuringACall);
			Run("playerlist shape: players.all is re-read per call", PlayerlistShapeReadsTheListAgain);
			Run("named export equals its namespace member", NamedExportEqualsNamespaceMember);
			Run("named export follows the namespace after a refresh", NamedExportFollowsNamespaceAfterRefresh);
			Run("parallel isolates keep their own host calls", ParallelIsolatesKeepTheirOwnHostCalls);

			Console.WriteLine(_failures == 0 ? "\nALL TESTS PASSED" : $"\n{_failures} TEST(S) FAILED");
			return _failures == 0 ? 0 : 1;
		}

		private static void Run(string name, Action body) {
			try {
				body();
				Console.WriteLine($"  ok   {name}");
			} catch (Exception e) {
				_failures++;
				Console.WriteLine($"  FAIL {name}\n       {e.GetType().Name}: {e.Message}");
			}
		}

		private static void Expect(string expected, string actual, string what) {
			if (expected != actual)
				throw new Exception($"{what}: expected '{expected}', got '{actual}'");
		}

		private static void Expect(bool condition, string what) {
			if (!condition)
				throw new Exception(what);
		}

		private static KeyValuePair<string, V8Value> Pair(string key, V8Value value)
			=> new(key, value);

		private static string ClassOf(V8Value value)
			=> value.Kind == V8ValueKind.Object ? value.ClassName : "value";

		private static V8Value Entry(V8Value host, string key)
			=> host.Entries.First(e => e.Key == key).Value;

		private static void CodecRoundTrip() {
			var host = V8Value.HostObject(new[] {
				Pair("undefined", V8Value.Undefined),
				Pair("null", V8Value.Null),
				Pair("bool", V8Value.BooleanValue(true)),
				Pair("number", V8Value.NumberValue(1.5)),
				Pair("text", V8Value.StringValue("h\u00e9llo")),
				Pair("big", V8Value.BigIntValue("123456789012345678901234567890")),
				Pair("symbol", V8Value.SymbolValue("tag")),
				Pair("array", V8Value.ArrayValue(new[] { V8Value.NumberValue(1.0), V8Value.StringValue("a") })),
				Pair("nested", V8Value.ObjectValue(new[] { Pair("x", V8Value.NumberValue(2.0)) })),
				Pair("date", V8Value.DateValue(1_700_000_000_000)),
				Pair("error", V8Value.ErrorValue("TypeError", "boom", "at test")),
				Pair("promise", V8Value.PromiseValue(12)),
				Pair("callback", V8Value.HostFunction(13)),
				Pair("method", V8Value.Method(14)),
				Pair("property", V8Value.Property(15, 16)),
			});

			var decoded = V8Codec.Decode(V8Codec.Encode(host));

			Expect(decoded.Kind == V8ValueKind.Object && decoded.ClassName == V8Value.HostClassName, "decoded host is not a Host object");
			Expect(decoded.Entries.Count == host.Entries.Count, $"entry count {decoded.Entries.Count} != {host.Entries.Count}");

			Expect(Entry(decoded, "undefined").Kind == V8ValueKind.Undefined, "undefined lost");
			Expect(Entry(decoded, "null").Kind == V8ValueKind.Null, "null lost");
			Expect(Entry(decoded, "bool").Boolean, "bool lost");
			Expect(Entry(decoded, "number").Number == 1.5, "number lost");
			Expect(Entry(decoded, "text").Text == "h\u00e9llo", "string lost");
			Expect(Entry(decoded, "big").Text == "123456789012345678901234567890", "bigint lost");
			Expect(Entry(decoded, "symbol").Text == "tag", "symbol lost");
			Expect(Entry(decoded, "array").Items.Count == 2, "array lost");
			Expect(Entry(decoded, "nested").Entries.Count == 1, "nested object lost");
			Expect(ClassOf(Entry(decoded, "date")) == V8Value.DateClassName, "date class lost");
			Expect(ClassOf(Entry(decoded, "error")) == V8Value.ErrorClassName, "error class lost");
			Expect(ClassOf(Entry(decoded, "promise")) == V8Value.PromiseClassName, "promise class lost");
			Expect(ClassOf(Entry(decoded, "callback")) == V8Value.CallbackClassName, "callback class lost");
			Expect(ClassOf(Entry(decoded, "method")) == V8Value.MethodClassName, "method class lost");
			Expect(ClassOf(Entry(decoded, "property")) == V8Value.PropertyClassName, "property class lost");
			Expect(Entry(Entry(decoded, "property"), "get").Number == 15, "property getter lost");
			Expect(Entry(Entry(decoded, "property"), "set").Number == 16, "property setter lost");
		}

		private static void HostObjectKindsSurviveTheCodec() {
			var api     = V8Value.HostObject(new[] {
				Pair("code", V8Value.NumberValue(7.0)),
				Pair("counter", V8Value.Property(201, 202)),
				Pair("ok", V8Value.Method(205)),
			});
			var decoded = V8Codec.Decode(V8Codec.Encode(api));

			Expect(decoded.Entries.Select(e => e.Key).SequenceEqual(new[] { "code", "counter", "ok" }), "entry order changed");
			Expect(ClassOf(Entry(decoded, "code")) == "value", "code must stay a plain value");
			Expect(ClassOf(Entry(decoded, "counter")) == V8Value.PropertyClassName, "counter must stay a Property");
			Expect(ClassOf(Entry(decoded, "ok")) == V8Value.MethodClassName, "ok must stay a Method");
		}

		private static void FromConversions() {
			Expect(V8Value.From(null).Kind == V8ValueKind.Null, "null");
			Expect(V8Value.From(true).Boolean, "bool");
			Expect(V8Value.From(42).Number == 42, "int");
			Expect(V8Value.From(42.5).Number == 42.5, "double");
			Expect(V8Value.From("text").Text == "text", "string");
			Expect(V8Value.From(Sample.Two).Number == 2, "enum");

			var array = V8Value.From(new[] { 1, 2, 3 });
			Expect(array.Kind == V8ValueKind.Array && array.Items.Count == 3, "array");

			var dictionary = V8Value.From(new Dictionary<string, object> { { "a", 1 }, { "b", "two" } });
			Expect(dictionary.Kind == V8ValueKind.Object && dictionary.Entries.Count == 2, "dictionary");
			Expect(Entry(dictionary, "b").Text == "two", "dictionary value");

			var date = V8Value.From(new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc));
			Expect(date.ClassName == V8Value.DateClassName, "date");

			var error = V8Value.From(new InvalidOperationException("boom"));
			Expect(error.ClassName == V8Value.ErrorClassName, "error class");
			Expect(Entry(error, "message").Text == "boom", "error message");

			Expect(V8Value.From(Guid.Empty).Kind == V8ValueKind.String, "guid");

			var property = V8Value.Property(1, 2);
			Expect(ReferenceEquals(V8Value.From(property), property), "V8Value must pass through untouched");

			var point = new Point { Name = "p", X = 3, Secret = "s" };
			point.Self = point;

			var poco = V8Value.From(point);
			Expect(poco.ClassName == nameof(Point), "poco class name");
			Expect(Entry(poco, "Name").Text == "p", "poco property");
			Expect(Entry(poco, "X").Number == 3, "poco value type property");
			Expect(Entry(poco, "Secret").Text == "s", "poco field");
			Expect(Entry(poco, "Self").Kind == V8ValueKind.Null, "cycle must become null");
		}

		private static void ToManagedConversions() {
			var host    = V8Value.ObjectValue(new[] {
				Pair("number", V8Value.NumberValue(3.0)),
				Pair("list", V8Value.ArrayValue(new[] { V8Value.StringValue("a") })),
				Pair("nested", V8Value.ObjectValue(new[] { Pair("flag", V8Value.BooleanValue(true)) })),
			});
			var managed = V8Value.ToManaged(host) as Dictionary<string, object>;

			Expect(managed != null, "object does not become a dictionary");
			Expect((double)managed["number"] == 3.0, "number");
			Expect(((object[])managed["list"])[0] as string == "a", "array");
			Expect(((Dictionary<string, object>)managed["nested"])["flag"] as bool? == true, "nested object");
		}

		private static void ModuleBindingEndToEnd() {
			using var iso = new Isolate();
			iso.DefineModule("fake", "version", "ping", "fetch", "api");
			iso.SetExport("fake", "version", V8Value.StringValue("1.2.3"));
			iso.SetExport("fake", "ping", V8Value.Method(203));
			iso.SetExport("fake", "fetch", V8Value.Method(204));
			iso.SetExport("fake", "api", V8Value.HostObject(new[] {
				Pair("code", V8Value.NumberValue(7.0)),
				Pair("counter", V8Value.Property(201, 202)),
				Pair("ok", V8Value.Method(205)),
			}));

			var writes = new List<ulong>();
			var answers = new Dictionary<ulong, Func<V8Value[], V8Value>> {
				[201] = _ => V8Value.NumberValue(41),
				[202] = _ => { writes.Add(202); return V8Value.Undefined; },
				[203] = _ => V8Value.StringValue("pong"),
				[204] = _ => V8Value.PromiseValue(9001),
				[205] = _ => V8Value.BooleanValue(true),
			};

			var (ok, error) = iso.Eval(
				"import { version, ping, fetch, api } from 'fake';\n" +
				"const pong    = ping();\n" +
				"const pending = fetch();\n" +
				"const first   = api.counter;\n" +
				"api.counter   = 9;\n" +
				"const second  = api.counter;\n" +
				"globalThis.__k = [\n" +
				"    version, first, second, pong,\n" +
				"    typeof pending.then, typeof api.ok, api.ok(),\n" +
				"    Object.getOwnPropertyNames(api).join(','), api.code,\n" +
				"].join('|');\n" +
				"export const v = 1;\n",
				answers
			);

			Expect(ok, $"module evaluation failed: {error}");

			var (checkedOk, failure) = iso.Eval(
				"const want = '1.2.3|41|41|pong|function|function|true|code,counter,ok|7';\n" +
				"if (globalThis.__k !== want) throw new Error('got ' + globalThis.__k);\n" +
				"export const v = 1;\n"
			);

			Expect(checkedOk, failure);
			Expect(writes.Count == 1, $"setter called {writes.Count} time(s)");
		}

		/// <summary>
		/// La forme exacte produite par <c>V8ScriptingContext.Members</c> : un `name` en valeur,
		/// toutes les propriétés derrière UN SEUL getter (le nom arrive dans le payload), puis les
		/// méthodes. C'est ce que voit le script pour un `Request` du module http.
		/// </summary>
		private static void ConverterSurfaceMatchesTheHttpModule() {
			using var iso = new Isolate();

			var request = V8Value.HostObject(new[] {
				Pair("name", V8Value.StringValue("Request")),
				Pair("statusCode", V8Value.Property(401)),
				Pair("statusText", V8Value.Property(401)),
				Pair("headers", V8Value.Property(401)),
				Pair("body", V8Value.Property(401)),
				Pair("certificate", V8Value.Property(401)),
				Pair("ok", V8Value.Method(403)),
			});

			var reads = new List<string>();
			var answers = new Dictionary<ulong, Func<V8Value[], V8Value>> {
				[410] = _ => {
					iso.Resolve(70, request);
					return V8Value.PromiseValue(70);
				},
				[401] = args => {
					var key = args.Length > 0 ? args[0].Text : string.Empty;
					reads.Add(key);

					return key switch {
						"statusCode"  => V8Value.NumberValue(200),
						"statusText"  => V8Value.StringValue("OK"),
						"headers"     => V8Value.HostObject(new[] { Pair("content-type", V8Value.StringValue("application/json")) }),
						"body"        => V8Value.HostObject(new[] { Pair("json", V8Value.Method(402)) }),
						"certificate" => V8Value.Undefined,
						_             => V8Value.Undefined,
					};
				},
				[402] = _ => {
					iso.Resolve(71, V8Value.HostObject(new[] { Pair("city", V8Value.StringValue("Paris")) }));
					return V8Value.PromiseValue(71);
				},
				[403] = _ => V8Value.BooleanValue(true),
			};

			iso.DefineModule("http", "get");
			iso.SetExport("http", "get", V8Value.Method(410));

			var (ok, error) = iso.Eval(
				"import { get } from 'http';\n" +
				"const res  = await get('https://example.invalid');\n" +
				"const body = await res.body.json();\n" +
				"globalThis.__c = [\n" +
				"    res.name, res.statusCode, res.statusText, res.headers['content-type'],\n" +
				"    typeof res.certificate, res.ok(), body.city,\n" +
				"].join('|');\n" +
				"export const v = 1;\n",
				answers
			);

			Expect(ok, $"evaluation failed: {error}");

			var (checkedOk, failure) = iso.Eval(
				"const want = 'Request|200|OK|application/json|undefined|true|Paris';\n" +
				"if (globalThis.__c !== want) throw new Error('got ' + globalThis.__c);\n" +
				"export const v = 1;\n"
			);

			Expect(checkedOk, failure);
			Expect(reads.Contains("statusCode") && reads.Contains("body"), $"getter keys: {string.Join(",", reads)}");
		}

		/// <summary>
		/// La ligne de log produite par <c>console.log/error</c> : un objet ne doit jamais apparaitre
		/// comme un nom de type CLR, et une erreur JS doit se lire comme dans un navigateur.
		/// </summary>
		private static void ConsoleLineFormatting() {
			Expect(ScriptingLogFormatter.Build(null) == string.Empty, "no argument");
			Expect(ScriptingLogFormatter.Build(new object[] { "a", 1, true }) == "a 1 true", "scalars");
			Expect(ScriptingLogFormatter.Build(new object[] { "[TCP Client]", null }) == "[TCP Client] null", "null argument");
			Expect(ScriptingLogFormatter.Build(new object[] { new object[] { 1, "b" } }) == "[1, b]", "array");

			var error = new Dictionary<string, object> {
				["name"]    = "TypeError",
				["message"] = "Cannot read properties of undefined (reading 'ok')",
				["stack"]   = "at module-1:3:48",
			};

			Expect(
				ScriptingLogFormatter.Build(new object[] { "[TCP Client]", error }) ==
				"[TCP Client] TypeError: Cannot read properties of undefined (reading 'ok')",
				"error object"
			);

			var response = new Dictionary<string, object> {
				["statusCode"] = 200.0,
				["ok"]         = true,
				["body"]       = new Dictionary<string, object> { ["city"] = "Paris" },
			};

			Expect(
				ScriptingLogFormatter.Build(new object[] { response }) ==
				"{ statusCode: 200, ok: true, body: { city: Paris } }",
				"plain object"
			);

			Expect(
				ScriptingLogFormatter.Build(new object[] { new InvalidOperationException("boom") }) ==
				"InvalidOperationException: boom",
				"exception"
			);
		}

		private static void AwaitedHostObjectKeepsItsMethods() {
			using var iso = new Isolate();
			iso.DefineModule("http", "get");
			iso.SetExport("http", "get", V8Value.Method(301));

			var answers = new Dictionary<ulong, Func<V8Value[], V8Value>> {
				[301] = _ => {
					iso.Resolve(77, V8Value.HostObject(new[] {
						Pair("statusCode", V8Value.Property(302)),
						Pair("ok", V8Value.Method(303)),
					}));
					return V8Value.PromiseValue(77);
				},
				[302] = _ => V8Value.NumberValue(200),
				[303] = _ => V8Value.BooleanValue(true),
			};

			var (ok, error) = iso.Eval(
				"import { get } from 'http';\n" +
				"const res = await get('https://example.invalid');\n" +
				"globalThis.__w = typeof res + '|' + typeof res.ok + '|' + typeof res.statusCode + '|' + res.statusCode + '|' + res.ok();\n" +
				"export const v = 1;\n",
				answers
			);

			Expect(ok, $"evaluation failed: {error}");

			var (checkedOk, failure) = iso.Eval(
				"if (globalThis.__w !== 'object|function|number|200|true') throw new Error('got ' + globalThis.__w);\n" +
				"export const v = 1;\n"
			);

			Expect(checkedOk, failure);
		}

		/// <summary>
		/// Deux isolates qui tournent en même temps (une session en a plusieurs : monde, joueurs, avatars).
		/// Chacun ne doit servir que ses propres appels hôtes, sinon `res` devient n'importe quoi.
		/// </summary>
		/// <summary>
		/// Une requête externe : l'hôte rend une Promise et ne la résout que bien plus tard, depuis un
		/// autre thread. Le `await` se réveille alors que l'isolate est au repos, puis rappelle l'hôte.
		/// </summary>
		private static void PromiseResolvedLater() {
			using var iso = new Isolate();
			iso.DefineModule("http", "get");
			iso.SetExport("http", "get", V8Value.Method(410));

			var answers = new Dictionary<ulong, Func<V8Value[], V8Value>> {
				[410] = _ => {
					Later(iso, 70, () => V8Value.HostObject(new[] {
						Pair("statusCode", V8Value.Property(411)),
						Pair("ok", V8Value.Method(412)),
					}));
					return V8Value.PromiseValue(70);
				},
				[411] = _ => V8Value.NumberValue(200),
				[412] = _ => V8Value.BooleanValue(true),
				[413] = args => V8Value.Undefined,
			};

			var (ok, error) = iso.Eval(
				"import { get } from 'http';\n" +
				"const res = await get('https://example.invalid');\n" +
				"console.log('after', res.statusCode, res.ok());\n" +
				"globalThis.__x = [typeof res, typeof res.ok, res.statusCode, res.ok()].join('|');\n" +
				"export const v = 1;\n",
				answers
			);

			Expect(ok, $"evaluation failed: {error}");

			var (checkedOk, failure) = iso.Eval(
				"if (globalThis.__x !== 'object|function|200|true') throw new Error('got ' + globalThis.__x);\n" +
				"export const v = 1;\n"
			);

			Expect(checkedOk, failure);
		}

		/// <summary>
		/// Même chose sur deux niveaux : la réponse, puis `await res.body.json()`, chacune résolue plus tard.
		/// </summary>
		private static void NestedPromisesResolvedLater() {
			using var iso = new Isolate();
			iso.DefineModule("http", "get");
			iso.SetExport("http", "get", V8Value.Method(420));

			var answers = new Dictionary<ulong, Func<V8Value[], V8Value>> {
				[420] = _ => {
					Later(iso, 80, () => V8Value.HostObject(new[] {
						Pair("body", V8Value.HostObject(new[] { Pair("json", V8Value.Method(421)) })),
					}));
					return V8Value.PromiseValue(80);
				},
				[421] = _ => {
					Later(iso, 81, () => V8Value.HostObject(new[] { Pair("city", V8Value.StringValue("Paris")) }));
					return V8Value.PromiseValue(81);
				},
			};

			var (ok, error) = iso.Eval(
				"import { get } from 'http';\n" +
				"const res  = await get();\n" +
				"const body = await res.body.json();\n" +
				"globalThis.__y = body.city;\n" +
				"export const v = 1;\n",
				answers
			);

			Expect(ok, $"evaluation failed: {error}");

			var (checkedOk, failure) = iso.Eval(
				"if (globalThis.__y !== 'Paris') throw new Error('got ' + globalThis.__y);\n" +
				"export const v = 1;\n"
			);

			Expect(checkedOk, failure);
		}

		private static void Later(Isolate iso, ulong promise, Func<V8Value> value) {
			var thread = new System.Threading.Thread(() => {
				System.Threading.Thread.Sleep(25);
				iso.Resolve(promise, value());
			}) { IsBackground = true };

			thread.Start();
		}

		/// <summary>
		/// Seuls les noms déclarés au module sont importables : une méthode exportée est appelable,
		/// un export non déclaré ne l'est pas (ni par nom, ni par le namespace).
		/// </summary>
		private static void OnlyExportedNamesAreReachable() {
			using var iso = new Isolate();
			iso.DefineModule("fake", "exported");
			iso.SetExport("fake", "exported", V8Value.Method(430));

			var answers = new Dictionary<ulong, Func<V8Value[], V8Value>> {
				[430] = _ => V8Value.StringValue("called"),
				[431] = _ => V8Value.StringValue("leaked"),
			};

			var (ok, error) = iso.Eval(
				"import { exported } from 'fake';\n" +
				"import * as ns from 'fake';\n" +
				"globalThis.__e = [typeof exported, exported(), typeof ns.hidden, Object.keys(ns).sort().join(',')].join('|');\n" +
				"export const v = 1;\n",
				answers
			);

			Expect(ok, $"evaluation failed: {error}");

			var (checkedOk, failure) = iso.Eval(
				"if (globalThis.__e !== 'function|called|undefined|default,exported') throw new Error('got ' + globalThis.__e);\n" +
				"export const v = 1;\n"
			);

			Expect(checkedOk, failure);

			var (hiddenOk, hiddenError) = iso.Eval(
				"import { hidden } from 'fake';\n" +
				"export const v = hidden;\n"
			);

			Expect(!hiddenOk, "importing a name the module does not export must fail");
			Expect(hiddenError.Contains("hidden"), $"unexpected error: {hiddenError}");
		}

		/// <summary>
		/// Export nommé de type variable : la valeur peut être réécrite entre deux appels du script
		/// (c'est ce que fait <c>RefreshLiveExports</c> avant chaque hook).
		/// </summary>
		private static void ModuleValueExportChanges() {
			using var iso = new Isolate();
			iso.DefineModule("players", "all");
			iso.SetExport("players", "all", V8Value.ArrayValue(new[] { V8Value.StringValue("A") }));

			var (ok, error) = iso.Eval(
				"import { all } from 'players';\n" +
				"globalThis.__all = all.join(',');\n" +
				"export const v = 1;\n"
			);

			Expect(ok, $"first evaluation failed: {error}");

			iso.SetExport("players", "all", V8Value.ArrayValue(new[] {
				V8Value.StringValue("A"), V8Value.StringValue("B"),
			}));

			var (second, secondError) = iso.Eval(
				"import { all } from 'players';\n" +
				"const seen = globalThis.__all;\n" +
				"globalThis.__all = all.join(',');\n" +
				"if (globalThis.__all !== 'A,B') throw new Error('before=' + seen + ' after=' + globalThis.__all);\n" +
				"export const v = 1;\n"
			);

			Expect(second, secondError);
		}

		/// <summary>
		/// Un accesseur vivant est relu à chaque accès : sur plusieurs lectures du même objet, la
		/// valeur suit l'état C# (joueurs qui arrivent, équipe qui change, ...).
		/// </summary>
		private static void LiveGetterChanges() {
			using var iso = new Isolate();
			iso.DefineModule("fake", "state");

			var tick = 0;
			var reds = 0;
			var answers = new Dictionary<ulong, Func<V8Value[], V8Value>> {
				[440] = _ => V8Value.HostObject(new[] {
					Pair("team", V8Value.Property(441)),
				}),
				[441] = _ => V8Value.HostObject(new[] {
					Pair("name", V8Value.StringValue("team-" + (++tick))),
					Pair("color", V8Value.HostObject(new[] { Pair("r", V8Value.Property(442)) })),
				}),
				[442] = _ => V8Value.NumberValue(++reds),
			};

			iso.SetExport("fake", "state", V8Value.Method(440));

			var (ok, error) = iso.Eval(
				"import { state } from 'fake';\n" +
				"const s = state();\n" +
				"const first = s.team.name;\n" +
				"const second = s.team.name;\n" +
				"const r1 = 255 * s.team.color.r;\n" +
				"const r2 = 255 * s.team.color.r;\n" +
				"globalThis.__live = [first, second, r1, r2].join('|');\n" +
				"export const v = 1;\n",
				answers
			);

			Expect(ok, $"evaluation failed: {error}");

			var (checkedOk, failure) = iso.Eval(
				"if (globalThis.__live !== 'team-1|team-2|255|510') throw new Error('got ' + globalThis.__live);\n" +
				"export const v = 1;\n"
			);

			Expect(checkedOk, failure);
		}

		/// <summary>
		/// <code>
		/// import { pro, next } from 'test';
		/// var a = pro === 0;
		/// next();
		/// var b = pro === 1;
		/// return a === b;
		/// </code>
		/// Un export nommé est une valeur : elle ne bouge pas pendant l'appel, et c'est la
		/// réécriture entre deux hooks (<c>RefreshLiveExports</c>) qui la remet à jour.
		/// </summary>
		private static void NamedPropertyExportIsFrozenDuringACall() {
			using var iso = new Isolate();

			var counter = 0;
			iso.DefineModule("test", "pro", "next");
			iso.SetExport("test", "pro", V8Value.NumberValue(counter));
			iso.SetExport("test", "next", V8Value.Method(450));

			var answers = new Dictionary<ulong, Func<V8Value[], V8Value>> {
				[450] = _ => { counter++; return V8Value.Undefined; },
			};

			var (ok, error) = iso.Eval(
				"import { pro, next } from 'test';\n" +
				"var a = pro === 0;\n" +
				"next();\n" +
				"var b = pro === 1;\n" +
				"globalThis.__pro = [a, b, a === b].join('|');\n" +
				"export const v = 1;\n",
				answers
			);

			Expect(ok, $"evaluation failed: {error}");
			Expect(counter == 1, $"next() did not run (counter={counter})");

			var (checkedOk, failure) = iso.Eval(
				"if (globalThis.__pro !== 'true|false|false') throw new Error('got ' + globalThis.__pro);\n" +
				"export const v = 1;\n"
			);

			Expect(checkedOk, failure);

			iso.SetExport("test", "pro", V8Value.NumberValue(counter));

			var (refreshed, refreshedError) = iso.Eval(
				"import { pro } from 'test';\n" +
				"if (pro !== 1) throw new Error('pro=' + pro);\n" +
				"globalThis.__pro = String(pro);\n" +
				"export const v = 1;\n"
			);

			Expect(refreshed, refreshedError);
		}

		/// <summary>
		/// <code>
		/// import test from 'test';
		/// var a = test.pro === 0;
		/// test.next();
		/// var b = test.pro === 1;
		/// return a === b;
		/// </code>
		/// Le namespace expose <c>pro</c> par un accesseur : la valeur est relue à chaque accès,
		/// donc <c>a</c> et <c>b</c> sont tous les deux vrais. C'est ce que voit <c>playerlist.js</c>.
		/// </summary>
		private static void NamespacePropertyIsLiveDuringACall() {
			using var iso = new Isolate();

			var counter = 0;
			iso.DefineModule("test", "pro", "next");
			iso.SetExport("test", "default", V8Value.HostObject(new[] {
				Pair("pro", V8Value.Property(451)),
				Pair("next", V8Value.Method(452)),
			}));

			var answers = new Dictionary<ulong, Func<V8Value[], V8Value>> {
				[451] = _ => V8Value.NumberValue(counter),
				[452] = _ => { counter++; return V8Value.Undefined; },
			};

			var (ok, error) = iso.Eval(
				"import test from 'test';\n" +
				"var a = test.pro === 0;\n" +
				"test.next();\n" +
				"var b = test.pro === 1;\n" +
				"globalThis.__ns = [a, b, a === b].join('|');\n" +
				"export const v = 1;\n",
				answers
			);

			Expect(ok, $"evaluation failed: {error}");

			var (checkedOk, failure) = iso.Eval(
				"if (globalThis.__ns !== 'true|true|true') throw new Error('got ' + globalThis.__ns);\n" +
				"export const v = 1;\n"
			);

			Expect(checkedOk, failure);
		}

		/// <summary>
		/// La forme de <c>playerlist.js</c> : la liste est relue à chaque passage dans le callback,
		/// donc les joueurs arrivés et les équipes changées sont vus au tour suivant.
		/// </summary>
		private static void PlayerlistShapeReadsTheListAgain() {
			using var iso = new Isolate();

			var players = new List<string> { "A" };
			var reads   = 0;
			iso.DefineModule("players", "all", "add");
			iso.SetExport("players", "default", V8Value.HostObject(new[] {
				Pair("all", V8Value.Property(461)),
				Pair("add", V8Value.Method(462)),
			}));

			var answers = new Dictionary<ulong, Func<V8Value[], V8Value>> {
				[461] = _ => {
					reads++;
					var items = new List<V8Value>();
					foreach (var player in players)
						items.Add(V8Value.ObjectValue(new[] { Pair("name", V8Value.StringValue(player)) }));
					return V8Value.ArrayValue(items);
				},
				[462] = _ => { players.Add("B"); return V8Value.Undefined; },
			};

			var (ok, error) = iso.Eval(
				"import players from 'players';\n" +
				"const before = players.all.map(p => p.name).join(',');\n" +
				"players.add();\n" +
				"const after = players.all.map(p => p.name).join(',');\n" +
				"globalThis.__list = before + '|' + after;\n" +
				"export const v = 1;\n",
				answers
			);

			Expect(ok, $"evaluation failed: {error}");
			Expect(reads == 2, $"players.all read {reads} time(s), expected 2");

			var (checkedOk, failure) = iso.Eval(
				"if (globalThis.__list !== 'A|A,B') throw new Error('got ' + globalThis.__list);\n" +
				"export const v = 1;\n"
			);

			Expect(checkedOk, failure);
		}

		/// <summary>
		/// <code>
		/// import { a } from 'test';
		/// import test from 'test';
		/// a === test.a   // true
		/// </code>
		/// L'export nommé et le membre du namespace sont deux chemins vers la même valeur : les
		/// scalaires se comparent par valeur, que l'export soit une valeur ou un accesseur.
		/// </summary>
		private static void NamedExportEqualsNamespaceMember() {
			using var iso = new Isolate();
			iso.DefineModule("test", "a", "s", "b", "o");
			iso.SetExport("test", "a", V8Value.NumberValue(7));
			iso.SetExport("test", "s", V8Value.StringValue("hi"));
			iso.SetExport("test", "b", V8Value.BooleanValue(true));
			iso.SetExport("test", "o", V8Value.ObjectValue(new[] { Pair("x", V8Value.NumberValue(1)) }));
			iso.SetExport("test", "default", V8Value.HostObject(new[] {
				Pair("a", V8Value.Property(470)),
				Pair("s", V8Value.Property(471)),
				Pair("b", V8Value.Property(472)),
				Pair("o", V8Value.Property(473)),
			}));

			var answers = new Dictionary<ulong, Func<V8Value[], V8Value>> {
				[470] = _ => V8Value.NumberValue(7),
				[471] = _ => V8Value.StringValue("hi"),
				[472] = _ => V8Value.BooleanValue(true),
				[473] = _ => V8Value.ObjectValue(new[] { Pair("x", V8Value.NumberValue(1)) }),
			};

			var (ok, error) = iso.Eval(
				"import { a, s, b, o } from 'test';\n" +
				"import test from 'test';\n" +
				"globalThis.__eq = [\n" +
				"    a === test.a, s === test.s, b === test.b,\n" +
				"    o === test.o, JSON.stringify(o) === JSON.stringify(test.o),\n" +
				"].join('|');\n" +
				"export const v = 1;\n",
				answers
			);

			Expect(ok, $"evaluation failed: {error}");

			var (checkedOk, failure) = iso.Eval(
				"if (globalThis.__eq !== 'true|true|true|false|true') throw new Error('got ' + globalThis.__eq);\n" +
				"export const v = 1;\n"
			);

			Expect(checkedOk, failure);
		}

		/// <summary>
		/// Même chose quand la valeur bouge : tant que l'export nommé n'est pas réécrit, il diverge
		/// du namespace (qui relit l'accesseur) ; après la réécriture, l'égalité revient.
		/// C'est exactement le contrat de <c>RefreshLiveExports</c> avant chaque hook.
		/// </summary>
		private static void NamedExportFollowsNamespaceAfterRefresh() {
			using var iso = new Isolate();

			var counter = 0;
			iso.DefineModule("test", "a");
			iso.SetExport("test", "a", V8Value.NumberValue(counter));
			iso.SetExport("test", "default", V8Value.HostObject(new[] {
				Pair("a", V8Value.Property(480)),
			}));

			var answers = new Dictionary<ulong, Func<V8Value[], V8Value>> {
				[480] = _ => V8Value.NumberValue(counter),
			};

			string Script(string sink) =>
				"import { a } from 'test';\n" +
				"import test from 'test';\n" +
				$"globalThis.{sink} = [a, test.a, a === test.a].join('|');\n" +
				"export const v = 1;\n";

			Expect(iso.Eval(Script("__e1"), answers).Ok, "first evaluation failed");

			counter = 1;

			Expect(iso.Eval(Script("__e2"), answers).Ok, "second evaluation failed");

			iso.SetExport("test", "a", V8Value.NumberValue(counter));

			Expect(iso.Eval(Script("__e3"), answers).Ok, "third evaluation failed");

			var (checkedOk, failure) = iso.Eval(
				"const want = ['0|0|true', '0|1|false', '1|1|true'];\n" +
				"const got  = [globalThis.__e1, globalThis.__e2, globalThis.__e3];\n" +
				"if (got.join(' ; ') !== want.join(' ; ')) throw new Error('got ' + got.join(' ; '));\n" +
				"export const v = 1;\n"
			);

			Expect(checkedOk, failure);
		}

		private static void ParallelIsolatesKeepTheirOwnHostCalls() {
			using var first  = new Isolate();
			using var second = new Isolate();

			var firstTask  = System.Threading.Tasks.Task.Run(() => Call(iso: first, get: 401, ok: 402, promise: 41));
			var secondTask = System.Threading.Tasks.Task.Run(() => Call(iso: second, get: 501, ok: 502, promise: 51));
			System.Threading.Tasks.Task.WaitAll(firstTask, secondTask);

			Expect(firstTask.Result == "object|function|true", $"first isolate got '{firstTask.Result}'");
			Expect(secondTask.Result == "object|function|true", $"second isolate got '{secondTask.Result}'");
		}

		private static string Call(Isolate iso, ulong get, ulong ok, ulong promise) {
			iso.DefineModule("http", "get");
			iso.SetExport("http", "get", V8Value.Method(get));

			var answers = new Dictionary<ulong, Func<V8Value[], V8Value>> {
				[get] = _ => {
					iso.Resolve(promise, V8Value.HostObject(new[] {
						Pair("statusCode", V8Value.NumberValue(200)),
						Pair("ok", V8Value.Method(ok)),
					}));
					return V8Value.PromiseValue(promise);
				},
				[ok] = _ => V8Value.BooleanValue(true),
			};

			var (evaluated, error) = iso.Eval(
				"import { get } from 'http';\n" +
				"const res = await get();\n" +
				"globalThis.__p = typeof res + '|' + typeof res.ok + '|' + res.ok();\n" +
				"export const v = 1;\n",
				answers
			);

			if (!evaluated)
				return $"error: {error}";

			var (checkedOk, failure) = iso.Eval(
				"if (globalThis.__p !== 'object|function|true') throw new Error('got ' + globalThis.__p);\n" +
				"export const v = 1;\n"
			);

			return checkedOk ? "object|function|true" : failure;
		}
	}
}
