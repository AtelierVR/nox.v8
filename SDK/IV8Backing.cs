namespace Nox.V8 {
	public interface IV8Backing {
		public void Invoke(string method, params object[] args);

		public object Call(string method, object[] args);

		public T Call<T>(string method, object[] args);
	}
}
