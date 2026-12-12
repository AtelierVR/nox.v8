using System.Threading.Tasks;

namespace Cysharp.Threading.Tasks {
	public readonly struct UniTask {
		private readonly Task _task;

		public UniTask(Task task) => _task = task;

		public Task AsTask() => _task ?? Task.CompletedTask;
	}

	public readonly struct UniTask<T> {
		private readonly Task<T> _task;

		public UniTask(Task<T> task) => _task = task;

		public Task<T> AsTask() => _task;
	}

	public static class UniTaskExtensions {
		public static Task AsTask(this UniTask task) => task.AsTask();

		public static Task<T> AsTask<T>(this UniTask<T> task) => task.AsTask();

		public static UniTask AsUniTask(this Task task) => new(task);

		public static UniTask<T> AsUniTask<T>(this Task<T> task) => new(task);
	}
}
