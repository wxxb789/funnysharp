namespace FunnySharp;

public static partial class CheckExtensions
{
    private static Task<Result<TValue, TError>> CheckTask<TValue, TError>(
        Result<TValue, TError> result,
        Task<UnitResult<TError>> task)
    {
        if (task is null)
        {
            return Task.FromException<Result<TValue, TError>>(
                new NullReferenceException("The check returned a null task."));
        }

        if (task.IsCompletedSuccessfully)
        {
            try
            {
                return Task.FromResult(
                    CheckedOrFailure(result, task.GetAwaiter().GetResult()));
            }
            catch (Exception exception)
            {
                return Result.FromException<Result<TValue, TError>>(exception);
            }
        }

        return CheckPending(result, task);
    }

    private static Task<Result<TValue, TError>> CheckPending<TValue, TError>(
        Result<TValue, TError> result,
        Task<UnitResult<TError>> task) =>
        Result.TransformTask(task, unit => CheckedOrFailure(result, unit));

    private static ValueTask<Result<TValue, TError>> CompleteValueTask<TValue, TError>(
        Result<TValue, TError> result,
        ValueTask<UnitResult<TError>> task)
    {
        if (task.IsCompletedSuccessfully)
        {
            try
            {
                return ValueTask.FromResult(
                    CheckedOrFailure(result, task.Result));
            }
            catch (Exception exception)
            {
                return new ValueTask<Result<TValue, TError>>(
                    Result.FromException<Result<TValue, TError>>(exception));
            }
        }

        return new ValueTask<Result<TValue, TError>>(
            CheckTask(result, AsTask(task)));
    }

    private static ValueTask<Validation<TValue, TError>> RunAsyncChecks<TValue, TError, TCheck>(
        TValue value,
        TCheck[] checks,
        CancellationToken cancellationToken,
        Func<TCheck, TValue, CancellationToken, ValueTask<UnitResult<TError>>> invoke)
    {
        List<TError>? errors = null;

        for (var index = 0; index < checks.Length; index++)
        {
            var task = invoke(checks[index], value, cancellationToken);

            if (task.IsCompletedSuccessfully)
            {
                try
                {
                    AddError(task.Result, ref errors);
                }
                catch (Exception exception)
                {
                    return new ValueTask<Validation<TValue, TError>>(
                        Result.FromException<Validation<TValue, TError>>(exception));
                }

                continue;
            }

            var asTask = AsTask(task);

            if (asTask.IsCompletedSuccessfully)
            {
                try
                {
                    AddError(asTask.GetAwaiter().GetResult(), ref errors);
                }
                catch (Exception exception)
                {
                    return new ValueTask<Validation<TValue, TError>>(
                        Result.FromException<Validation<TValue, TError>>(exception));
                }

                continue;
            }

            if (asTask.IsCanceled)
            {
                return new ValueTask<Validation<TValue, TError>>(
                    CanceledTask<Validation<TValue, TError>>(asTask));
            }

            if (asTask.IsFaulted)
            {
                return new ValueTask<Validation<TValue, TError>>(
                    FaultedTask<Validation<TValue, TError>>(asTask));
            }

            return new ValueTask<Validation<TValue, TError>>(
                new CheckAllState<TValue, TError, TCheck>(
                        value,
                        checks,
                        index,
                        errors,
                        cancellationToken,
                        invoke)
                    .Continue(asTask));
        }

        return ValueTask.FromResult(BuildValidation(value, errors));
    }

    private static Task<UnitResult<TError>> Invoke<TValue, TError>(
        Func<TValue, Task<UnitResult<TError>>> check,
        TValue value)
    {
        try
        {
            return check(value);
        }
        catch (OperationCanceledException cancellation)
        {
            return Result.FromException<UnitResult<TError>>(cancellation);
        }
        catch (Exception exception)
        {
            return Task.FromException<UnitResult<TError>>(exception);
        }
    }

    private static Task<UnitResult<TError>> Invoke<TValue, TError>(
        Func<TValue, CancellationToken, Task<UnitResult<TError>>> check,
        TValue value,
        CancellationToken cancellationToken)
    {
        try
        {
            return check(value, cancellationToken);
        }
        catch (OperationCanceledException cancellation)
        {
            return Result.FromException<UnitResult<TError>>(cancellation);
        }
        catch (Exception exception)
        {
            return Task.FromException<UnitResult<TError>>(exception);
        }
    }

    private static ValueTask<UnitResult<TError>> Invoke<TValue, TError>(
        Func<TValue, ValueTask<UnitResult<TError>>> check,
        TValue value)
    {
        try
        {
            return check(value);
        }
        catch (OperationCanceledException cancellation)
        {
            return new ValueTask<UnitResult<TError>>(
                Result.FromException<UnitResult<TError>>(cancellation));
        }
        catch (Exception exception)
        {
            return new ValueTask<UnitResult<TError>>(
                Task.FromException<UnitResult<TError>>(exception));
        }
    }

    private static ValueTask<UnitResult<TError>> Invoke<TValue, TError>(
        Func<TValue, CancellationToken, ValueTask<UnitResult<TError>>> check,
        TValue value,
        CancellationToken cancellationToken)
    {
        try
        {
            return check(value, cancellationToken);
        }
        catch (OperationCanceledException cancellation)
        {
            return new ValueTask<UnitResult<TError>>(
                Result.FromException<UnitResult<TError>>(cancellation));
        }
        catch (Exception exception)
        {
            return new ValueTask<UnitResult<TError>>(
                Task.FromException<UnitResult<TError>>(exception));
        }
    }

    private static ValueTask<UnitResult<TError>> InvokeTask<TValue, TError>(
        Func<TValue, Task<UnitResult<TError>>> check,
        TValue value,
        CancellationToken _) =>
        AsValueTask(Invoke(check, value));

    private static ValueTask<UnitResult<TError>> InvokeTaskWithToken<TValue, TError>(
        Func<TValue, CancellationToken, Task<UnitResult<TError>>> check,
        TValue value,
        CancellationToken cancellationToken) =>
        AsValueTask(Invoke(check, value, cancellationToken));

    private static ValueTask<UnitResult<TError>> InvokeValue<TValue, TError>(
        Func<TValue, ValueTask<UnitResult<TError>>> check,
        TValue value,
        CancellationToken _) =>
        Invoke(check, value);

    private static ValueTask<UnitResult<TError>> InvokeValueWithToken<TValue, TError>(
        Func<TValue, CancellationToken, ValueTask<UnitResult<TError>>> check,
        TValue value,
        CancellationToken cancellationToken) =>
        Invoke(check, value, cancellationToken);

    private static Task<T> AsTask<T>(ValueTask<T> task)
    {
        try
        {
            return task.AsTask();
        }
        catch (OperationCanceledException cancellation)
        {
            return Result.FromException<T>(cancellation);
        }
        catch (Exception exception)
        {
            return Task.FromException<T>(exception);
        }
    }

    private static ValueTask<UnitResult<TError>> AsValueTask<TError>(
        Task<UnitResult<TError>>? task) =>
        task is null
            ? new ValueTask<UnitResult<TError>>(
                Task.FromException<UnitResult<TError>>(
                    new NullReferenceException("The check returned a null task.")))
            : new ValueTask<UnitResult<TError>>(task);

    private static Task<TResult> CanceledTask<TResult>(Task task)
    {
        try
        {
            task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException cancellation)
        {
            return Result.FromException<TResult>(cancellation);
        }

        return Task.FromException<TResult>(
            new InvalidOperationException("The task was expected to be canceled."));
    }

    private static Task<TResult> FaultedTask<TResult>(Task task)
    {
        var completion = new TaskCompletionSource<TResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        completion.TrySetException(task.Exception!.InnerExceptions);
        return completion.Task;
    }

    private static void CompleteFailure<T>(
        TaskCompletionSource<T> completion,
        Exception exception)
    {
        if (exception is OperationCanceledException cancellation)
        {
            completion.TrySetFromTask(Result.FromException<T>(cancellation));
        }
        else
        {
            completion.TrySetException(exception);
        }
    }

    private sealed class CheckAllState<TValue, TError, TCheck>
    {
        private readonly TValue value;
        private readonly TCheck[] checks;
        private readonly CancellationToken cancellationToken;
        private readonly Func<TCheck, TValue, CancellationToken, ValueTask<UnitResult<TError>>> invoke;
        private readonly TaskCompletionSource<Validation<TValue, TError>> completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private List<TError>? errors;
        private int index;

        internal CheckAllState(
            TValue value,
            TCheck[] checks,
            int index,
            List<TError>? errors,
            CancellationToken cancellationToken,
            Func<TCheck, TValue, CancellationToken, ValueTask<UnitResult<TError>>> invoke)
        {
            this.value = value;
            this.checks = checks;
            this.index = index;
            this.errors = errors;
            this.cancellationToken = cancellationToken;
            this.invoke = invoke;
        }

        internal Task<Validation<TValue, TError>> Continue(Task<UnitResult<TError>> task)
        {
            try
            {
                Observe(task);
            }
            catch (Exception exception)
            {
                CompleteFailure(completion, exception);
            }

            return completion.Task;
        }

        private void Observe(Task<UnitResult<TError>> task)
        {
            if (task.IsCompletedSuccessfully)
            {
                Resume(task);
                return;
            }

            if (task.IsCanceled)
            {
                completion.TrySetFromTask(
                    CanceledTask<Validation<TValue, TError>>(task));
                return;
            }

            if (task.IsFaulted)
            {
                completion.TrySetException(task.Exception!.InnerExceptions);
                return;
            }

            _ = task.ContinueWith(
                static (completed, state) =>
                    ((CheckAllState<TValue, TError, TCheck>)state!).OnCompleted(completed),
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private void OnCompleted(Task<UnitResult<TError>> task)
        {
            try
            {
                if (task.IsCanceled)
                {
                    completion.TrySetFromTask(
                        CanceledTask<Validation<TValue, TError>>(task));
                    return;
                }

                if (task.IsFaulted)
                {
                    completion.TrySetException(task.Exception!.InnerExceptions);
                    return;
                }

                Resume(task);
            }
            catch (Exception exception)
            {
                CompleteFailure(completion, exception);
            }
        }

        private void Resume(Task<UnitResult<TError>> task)
        {
            try
            {
                var check = task.GetAwaiter().GetResult();
                AddError(check, ref errors);

                for (var next = index + 1; next < checks.Length; next++)
                {
                    index = next;
                    var taskNext = invoke(checks[next], value, cancellationToken);

                    if (taskNext.IsCompletedSuccessfully)
                    {
                        AddError(taskNext.Result, ref errors);
                        continue;
                    }

                    var asTask = AsTask(taskNext);

                    if (asTask.IsCompletedSuccessfully)
                    {
                        AddError(asTask.GetAwaiter().GetResult(), ref errors);
                        continue;
                    }

                    if (asTask.IsCanceled)
                    {
                        completion.TrySetFromTask(
                            CanceledTask<Validation<TValue, TError>>(asTask));
                        return;
                    }

                    if (asTask.IsFaulted)
                    {
                        completion.TrySetException(asTask.Exception!.InnerExceptions);
                        return;
                    }

                    Observe(asTask);
                    return;
                }

                completion.TrySetResult(BuildValidation(value, errors));
            }
            catch (Exception exception)
            {
                CompleteFailure(completion, exception);
            }
        }
    }
}
