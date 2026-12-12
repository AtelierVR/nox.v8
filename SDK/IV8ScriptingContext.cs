using Nox.Scripting;

namespace Nox.V8 {
	/// <summary>
	/// Extends <see cref="IScriptingContext"/> with direct access to the underlying
	/// V8 isolate instance. Implemented by the V8 backing classes.
	/// </summary>
	public interface IV8ScriptingContext : IScriptingContext {
		/// <summary>The V8 isolate executing the current script (a <c>Nox.V8.Runtime.V8Isolate</c>).</summary>
		object Isolate { get; }
	}
}
