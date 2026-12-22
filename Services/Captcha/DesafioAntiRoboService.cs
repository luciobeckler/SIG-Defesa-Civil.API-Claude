using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SIG_Defesa_Civil.API.Data.Configuration.Auth;

namespace SIG_Defesa_Civil.API.Services.Captcha
{
    /// <summary>
    /// Anti-robô por prova de trabalho, para a abertura pública de ocorrências.
    /// </summary>
    /// <remarks>
    /// O navegador do cidadão recebe um desafio e procura um número (nonce) tal que
    /// SHA-256(desafio + ":" + nonce) comece com <see cref="Dificuldade"/> bits zero.
    /// São ~260 mil tentativas em média: menos de um segundo para uma pessoa, e um
    /// custo que se multiplica para quem tenta enviar milhares de formulários.
    ///
    /// Por que não um captcha de terceiro (reCAPTCHA, Turnstile, hCaptcha): exigem
    /// conta num provedor e enviam dados do navegador do cidadão para fora — num
    /// sistema público com dados pessoais, isso pesa na LGPD. Aqui nada sai do
    /// servidor da prefeitura.
    ///
    /// Não substitui o rate limiting (RateLimitingExtensions): ele limita volume
    /// por IP; isto encarece cada envio. Juntos, cortam o script que enche o disco.
    ///
    /// O desafio é assinado com HMAC (o servidor não guarda estado para emitir),
    /// expira em 10 minutos e só pode ser usado uma vez (cache em memória).
    /// </remarks>
    public class DesafioAntiRoboService
    {
        /// <summary>Bits zero exigidos no início do hash. 18 ≈ 262 mil tentativas.</summary>
        public const int Dificuldade = 18;

        private static readonly TimeSpan Validade = TimeSpan.FromMinutes(10);

        private readonly byte[] _chave;
        private readonly IMemoryCache _usados;

        public DesafioAntiRoboService(IOptions<JwtSettings> jwt, IMemoryCache cache)
        {
            // Chave derivada do segredo JWT, com rótulo próprio: não exige
            // configuração nova e não reaproveita a chave JWT diretamente.
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(jwt.Value.SecretKey));
            _chave = hmac.ComputeHash(Encoding.UTF8.GetBytes("sig-defesa-civil/desafio-anti-robo/v1"));
            _usados = cache;
        }

        /// <summary>Novo desafio: "sal.expiraEmUnix.dificuldade" e sua assinatura.</summary>
        public (string Desafio, string Assinatura, int Dificuldade) Emitir()
        {
            var sal = Base64Url(RandomNumberGenerator.GetBytes(16));
            var expira = DateTimeOffset.UtcNow.Add(Validade).ToUnixTimeSeconds();
            var desafio = $"{sal}.{expira}.{Dificuldade}";
            return (desafio, Assinar(desafio), Dificuldade);
        }

        /// <summary>
        /// Valida a resposta. Devolve null se aceita, ou o motivo da recusa — para o
        /// log; ao cidadão vai sempre uma mensagem genérica.
        /// </summary>
        public string? Validar(string? desafio, string? assinatura, string? nonce)
        {
            if (string.IsNullOrWhiteSpace(desafio) || string.IsNullOrWhiteSpace(assinatura) || string.IsNullOrWhiteSpace(nonce))
                return "desafio ausente";

            if (nonce.Length > 20 || !nonce.All(char.IsDigit))
                return "nonce inválido";

            var esperada = Encoding.ASCII.GetBytes(Assinar(desafio));
            var recebida = Encoding.ASCII.GetBytes(assinatura);
            if (!CryptographicOperations.FixedTimeEquals(esperada, recebida))
                return "assinatura não confere";

            var partes = desafio.Split('.');
            if (partes.Length != 3 || !long.TryParse(partes[1], out var expira) || !int.TryParse(partes[2], out var dificuldade))
                return "desafio malformado";

            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expira)
                return "desafio expirado";

            if (dificuldade < Dificuldade)
                return "dificuldade abaixo da exigida";

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{desafio}:{nonce}"));
            if (!ComecaComBitsZero(hash, dificuldade))
                return "prova de trabalho não confere";

            // Uso único: o mesmo desafio resolvido não serve para dois envios.
            var chaveUso = $"desafio-usado:{desafio}";
            if (_usados.TryGetValue(chaveUso, out _))
                return "desafio já usado";
            _usados.Set(chaveUso, true, DateTimeOffset.FromUnixTimeSeconds(expira).AddMinutes(1));

            return null;
        }

        private string Assinar(string desafio)
        {
            using var hmac = new HMACSHA256(_chave);
            return Base64Url(hmac.ComputeHash(Encoding.UTF8.GetBytes(desafio)));
        }

        private static bool ComecaComBitsZero(byte[] hash, int bits)
        {
            var bytesInteiros = bits / 8;
            for (var i = 0; i < bytesInteiros; i++)
                if (hash[i] != 0) return false;

            var resto = bits % 8;
            return resto == 0 || (hash[bytesInteiros] >> (8 - resto)) == 0;
        }

        private static string Base64Url(byte[] dados) =>
            Convert.ToBase64String(dados).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
