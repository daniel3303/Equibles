namespace Equibles.Core.Exceptions;

public static class ExceptionChain
{
    // Walks InnerException and AggregateException.InnerExceptions so an EF or Polly wrapper
    // around OutOfMemoryException is treated the same as a bare OOM.
    public static bool ContainsOutOfMemory(Exception exception)
    {
        if (exception == null)
            return false;

        var pending = new Stack<Exception>();
        var seen = new HashSet<Exception>();
        pending.Push(exception);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (current == null || !seen.Add(current))
                continue;
            if (current is OutOfMemoryException)
                return true;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                    pending.Push(inner);
            }
            else if (current.InnerException != null)
            {
                pending.Push(current.InnerException);
            }
        }

        return false;
    }
}
