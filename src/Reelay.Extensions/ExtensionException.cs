namespace Reelay.Extensions;

/// <summary>A repository, package or install that fails a check or can't be fetched; the message is shown to the admin.</summary>
public sealed class ExtensionException(string message, Exception? inner = null) : Exception(message, inner);
