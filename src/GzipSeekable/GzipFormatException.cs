namespace GzipSeekable;

/// <summary>
/// The exception that is thrown when a gzip container or DEFLATE stream is malformed,
/// corrupt, or uses a feature this decoder does not support.
/// </summary>
public class GzipFormatException : System.Exception
{
    /// <summary>Initializes a new instance with a default message.</summary>
    public GzipFormatException()
        : base("Invalid or unsupported gzip/DEFLATE data") { }

    /// <summary>Initializes a new instance with the specified message.</summary>
    /// <param name="message">A description of the error.</param>
    public GzipFormatException(string message)
        : base(message) { }

    /// <summary>Initializes a new instance with the specified message and inner exception.</summary>
    /// <param name="message">A description of the error.</param>
    /// <param name="innerException">The underlying cause.</param>
    public GzipFormatException(string message, System.Exception innerException)
        : base(message, innerException) { }
}
