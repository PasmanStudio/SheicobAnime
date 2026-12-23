using AnimeIndex.Api.Infrastructure;
using Npgsql;

namespace AnimeIndex.Api.Tests;

public class ClientDisconnectTests
{
    private static readonly CancellationToken Aborted = new(canceled: true);

    private static NpgsqlException HandshakeCancelled() =>
        new("Exception while performing SSL handshake", new TaskCanceledException());

    [Fact]
    public void Cancelacion_directa_con_cliente_desconectado_es_del_cliente() =>
        Assert.True(ClientDisconnect.IsClientCancellation(new TaskCanceledException(), Aborted));

    [Fact]
    public void Cancelacion_envuelta_por_Npgsql_en_el_handshake_es_del_cliente() =>
        Assert.True(ClientDisconnect.IsClientCancellation(HandshakeCancelled(), Aborted));

    [Fact]
    public void Misma_excepcion_con_el_cliente_conectado_sigue_siendo_error() =>
        Assert.False(ClientDisconnect.IsClientCancellation(HandshakeCancelled(), CancellationToken.None));

    [Fact]
    public void Error_real_de_la_DB_no_se_oculta_aunque_el_cliente_se_haya_ido() =>
        Assert.False(ClientDisconnect.IsClientCancellation(
            new NpgsqlException("connection refused", new IOException()), Aborted));
}
