using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace SIG_Defesa_Civil.API.Extensions
{
    /// <summary>
    /// Limites de requisição por IP.
    /// </summary>
    /// <remarks>
    /// Não havia limite nenhum — nem aqui, nem no nginx — e isso deixou de ser
    /// tolerável ao abrir a criação de ocorrências ao público. Sem teto:
    ///
    /// • a abertura aceita envios de até 20 MB em série, enchendo disco e fila;
    /// • o acompanhamento é varrível por força bruta, porque o protocolo é
    ///   sequencial (AAAA-NNNN) e basta acertar o telefone, que não é segredo;
    /// • o login aceita tentativas infinitas de senha.
    ///
    /// Os limites são por usuário quando há login e por IP quando não há (ver
    /// <see cref="ChaveDeParticao"/>). A parte por IP depende de
    /// <c>X-Forwarded-For</c> trazer o endereço real. Quem garante isso é o nginx, que sobrescreve o cabeçalho com
    /// <c>$remote_addr</c> em vez de acrescentar ao que o cliente mandou — sem essa
    /// linha, qualquer um troca de "identidade" a cada requisição e o limite não
    /// vale nada.
    ///
    /// Isto é defesa contra volume, não contra robô. Um captcha na tela pública
    /// continua recomendado e exige escolha de provedor.
    /// </remarks>
    public static class RateLimitingExtensions
    {
        /// <summary>Abertura de ocorrência pelo cidadão.</summary>
        public const string AberturaPublica = "abertura-publica";

        /// <summary>Acompanhamento por protocolo + identificação.</summary>
        public const string ConsultaPublica = "consulta-publica";

        /// <summary>Autenticação.</summary>
        public const string Autenticacao = "autenticacao";

        public static IServiceCollection AddRateLimitingConfiguration(this IServiceCollection services)
        {
            services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

                // Teto geral, folgado: pega abuso grosseiro sem atrapalhar o uso
                // normal da equipe, que carrega listagens e anexos em sequência.
                // Por usuário quando há login, para ninguém da equipe dividir cota
                // com quem estiver no mesmo IP.
                options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(
                    contexto => RateLimitPartition.GetFixedWindowLimiter(
                        ChaveDeParticao(contexto),
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 300,
                            Window = TimeSpan.FromMinutes(1)
                        }));

                // A abertura tem DOIS públicos na mesma rota, e eles precisam de
                // tetos diferentes:
                //
                // • a equipe no balcão, logada, registra em sequência o que chega por
                //   telefone — o log de 03/12/2026 mostra uma única máquina com
                //   536 chamadas num dia. Um teto de 5/h travaria o atendimento.
                //   Cota por usuário, alta: só corta um token vazado em uso abusivo.
                // • o cidadão, anônimo, abre uma ou duas. Quinze por hora por IP
                //   comporta quem erra e refaz e quem divide IP (NAT de operadora,
                //   wi-fi de escola), e ainda corta o script que enche o disco.
                options.AddPolicy(AberturaPublica, contexto =>
                    UsuarioAutenticado(contexto)
                        ? RateLimitPartition.GetFixedWindowLimiter(
                            ChaveDeParticao(contexto),
                            _ => new FixedWindowRateLimiterOptions
                            {
                                PermitLimit = 120,
                                Window = TimeSpan.FromHours(1)
                            })
                        : RateLimitPartition.GetFixedWindowLimiter(
                            ChaveDeParticao(contexto),
                            _ => new FixedWindowRateLimiterOptions
                            {
                                PermitLimit = 15,
                                Window = TimeSpan.FromHours(1)
                            }));

                // Consulta é barata e legítima de repetir, mas é o alvo da varredura
                // de protocolo. Vinte em dez minutos atende o cidadão e inviabiliza
                // percorrer a base.
                options.AddPolicy(ConsultaPublica, contexto =>
                    RateLimitPartition.GetFixedWindowLimiter(
                        ChaveDeParticao(contexto),
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 20,
                            Window = TimeSpan.FromMinutes(10)
                        }));

                // Login é sempre anônimo, então por IP. Vinte em quinze minutos deixa
                // uma equipe inteira entrar pelo mesmo IP de manhã e ainda transforma
                // força bruta numa tarefa de anos.
                options.AddPolicy(Autenticacao, contexto =>
                    RateLimitPartition.GetFixedWindowLimiter(
                        ChaveDeParticao(contexto),
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 20,
                            Window = TimeSpan.FromMinutes(15)
                        }));

                // Resposta de recusa: diz quanto esperar, sem revelar o limite.
                options.OnRejected = async (contexto, _) =>
                {
                    if (contexto.Lease.TryGetMetadata(MetadataName.RetryAfter, out var espera))
                        contexto.HttpContext.Response.Headers.RetryAfter =
                            ((int)espera.TotalSeconds).ToString(CultureInfo.InvariantCulture);

                    contexto.HttpContext.Response.ContentType = "application/json";
                    await contexto.HttpContext.Response.WriteAsync(
                        """{"sucesso":false,"mensagem":"Muitas requisições. Aguarde alguns minutos e tente de novo.","dados":null,"codigoErro":"LIMITE_EXCEDIDO"}""");
                };
            });

            return services;
        }

        /// <summary>
        /// Contra quem a cota é contada: o usuário, quando há login; o IP, quando não.
        /// </summary>
        /// <remarks>
        /// Depende de o <c>UseRateLimiter()</c> vir DEPOIS do <c>UseAuthentication()</c>
        /// no <c>Program.cs</c> — antes dele, <c>User</c> está sempre vazio e todo mundo
        /// cai na cota do IP, inclusive a equipe.
        /// </remarks>
        private static string ChaveDeParticao(HttpContext contexto)
        {
            if (UsuarioAutenticado(contexto))
            {
                var id = contexto.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                         ?? contexto.User.FindFirst("sub")?.Value;
                if (!string.IsNullOrEmpty(id))
                    return $"usuario:{id}";
            }

            return $"ip:{IpDoCliente(contexto)}";
        }

        private static bool UsuarioAutenticado(HttpContext contexto) =>
            contexto.User.Identity?.IsAuthenticated == true;

        /// <summary>
        /// IP que identifica o cliente para fins de limite.
        /// Espelha o <c>ObterIpCliente</c> do controller base de propósito: se os
        /// dois divergirem, o limite conta um endereço e a auditoria registra outro.
        /// </summary>
        private static string IpDoCliente(HttpContext contexto)
        {
            var encaminhado = contexto.Request.Headers["X-Forwarded-For"].FirstOrDefault();
            if (!string.IsNullOrEmpty(encaminhado))
                return encaminhado.Split(',')[0].Trim();

            return contexto.Connection.RemoteIpAddress?.ToString() ?? "desconhecido";
        }
    }
}
