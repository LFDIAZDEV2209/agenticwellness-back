namespace CoppAddresd.Auth.Exceptions;

internal sealed class AccountLockedException(string message) : InvalidOperationException(message);
