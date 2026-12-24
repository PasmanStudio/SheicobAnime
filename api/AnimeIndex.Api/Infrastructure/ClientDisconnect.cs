namespace AnimeIndex.Api.Infrastructure;

/// <summary>
/// Distingue "el cliente cortó el request" de un error del servidor.
/// </summary>
public static class ClientDisconnect
{
    /// <summary>
    /// true si el request ya fue abortado por el cliente Y la excepción es una
    /// cancelación, directa o envuelta. Npgsql envuelve la cancelación cuando
    /// ocurre abriendo la conexión: <c>NpgsqlException("Exception while performing
    /// SSL handshake")</c> con un <c>TaskCanceledException</c> adentro. Un
    /// <c>catch (OperationCanceledException)</c> a secas no la ve y termina en
    /// Sentry como error (caso real: PUT /progress al cerrar la pestaña).
    ///
    /// Las dos condiciones van juntas a propósito: un timeout real de la DB con
    /// el cliente todavía esperando tiene que seguir siendo un error.
    /// </summary>
    public static bool IsClientCancellation(Exception exception, CancellationToken requestAborted)
    {
        if (!requestAborted.IsCancellationRequested) return false;

        for (Exception? e = exception; e is not null; e = e.InnerException)
        {
            if (e is OperationCanceledException) return true;
        }

        return false;
    }
}
