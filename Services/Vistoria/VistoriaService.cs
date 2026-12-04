using Microsoft.EntityFrameworkCore;
using SIG_Defesa_Civil.API.Data.DTO.Requests.Ocorrencias;
using SIG_Defesa_Civil.API.Data.DTO.Responses.Ocorrencias;
using SIG_Defesa_Civil.API.Data.Entities.Tabelas.Ocorrencia;
using SIG_Defesa_Civil.API.Data.Models;
using SIG_Defesa_Civil.API.Data.Models.Tabelas;
using SIG_Defesa_Civil.API.Enums;
using SIG_Defesa_Civil.API.Services.Storage;

namespace SIG_Defesa_Civil.API.Services.Vistoria
{
    public class VistoriaService : IVistoriaService
    {
        private readonly DefesaCivilContext _context;
        private readonly IStorageService _storageService;
        private readonly ILogger<VistoriaService> _logger;

        private const int MaxTentativas = 3;

        public VistoriaService(
            DefesaCivilContext context,
            IStorageService storageService,
            ILogger<VistoriaService> logger)
        {
            _context = context;
            _storageService = storageService;
            _logger = logger;
        }

        // ═══════════════════════════════════════════════════════════════════════════
        // ETAPA 3 — AGENDAMENTO
        // ═══════════════════════════════════════════════════════════════════════════

        public async Task<AgendamentoVistoriaDto> AgendarAsync(
            int ocorrenciaId,
            RegistrarAgendamentoVistoriaRequest request,
            int usuarioId)
        {
            var ocorrencia = await _context.Ocorrencias
                .Where(o => o.DeletedAt == null)
                .FirstOrDefaultAsync(o => o.Id == ocorrenciaId)
                ?? throw new InvalidOperationException($"Ocorrência {ocorrenciaId} não encontrada.");

            // Permite agendamento no primeiro ciclo (EM_AVALIACAO) ou no re-agendamento (VISTORIA_SOLICITADA)
            if (ocorrencia.Status != StatusOcorrencia.EM_AVALIACAO &&
                ocorrencia.Status != StatusOcorrencia.VISTORIA_SOLICITADA)
                throw new InvalidOperationException(
                    $"O agendamento só pode ser criado quando a ocorrência está EM_AVALIACAO ou VISTORIA_SOLICITADA. " +
                    $"Status atual: {ocorrencia.Status}.");

            // Auto-incrementa o número do agendamento dentro da ocorrência
            var proximoNumero = await _context.AgendamentosVistoria
                .Where(a => a.OcorrenciaId == ocorrenciaId)
                .MaxAsync(a => (int?)a.Numero) ?? 0;
            proximoNumero += 1;

            // Re-agendamento: só pode haver um ciclo ATIVO por ocorrência.
            //
            // Sem isto, cada "Novo Agendamento" acumulava outro ATIVO, e os dois lados
            // passavam a olhar para registros diferentes — a listagem devolve por Numero
            // crescente, então a tela pegava o ATIVO mais antigo (`find`) enquanto o
            // registro da vistoria usa o de maior Numero. Resultado em produção: o botão
            // "Registrar Vistoria" aparecia porque o agendamento antigo tinha equipe, e o
            // POST morria em 422 contra o novo, que não tinha. A equipe perdia a vistoria
            // inteira já preenchida em campo.
            var ativosAnteriores = await _context.AgendamentosVistoria
                .Where(a => a.OcorrenciaId == ocorrenciaId && a.Status == StatusAgendamento.ATIVO)
                .OrderByDescending(a => a.Numero)
                .ToListAsync();

            // A equipe designada acompanha o re-agendamento: quem não compareceu costuma
            // ser quem volta. Sem herdar, todo re-agendamento zerava a equipe em silêncio
            // e travava a etapa 4 até alguém reatribuir — a origem das ocorrências presas.
            // Continua editável pelo botão "Alterar equipe".
            var anteriorComEquipe = ativosAnteriores
                .FirstOrDefault(a => a.Vistoriador1Id.HasValue);

            foreach (var anterior in ativosAnteriores)
                anterior.Status = StatusAgendamento.CANCELADO;

            // Deriva a hora de referência da tentativa a partir do turno e força UTC
            var horaReferencia = request.Turno == TurnoVistoria.MANHA
                ? new TimeOnly(8, 0)
                : new TimeOnly(13, 0);
            var dataHoraTentativa = DateTime.SpecifyKind(
                request.Data.ToDateTime(horaReferencia), DateTimeKind.Utc);

            var agendamento = new AgendamentoVistoria
            {
                OcorrenciaId = ocorrenciaId,
                Numero = proximoNumero,
                Status = StatusAgendamento.ATIVO,
                Data = request.Data,
                Turno = request.Turno,
                Vistoriador1Id = anteriorComEquipe?.Vistoriador1Id,
                Vistoriador2Id = anteriorComEquipe?.Vistoriador2Id,
                Vistoriador3Id = anteriorComEquipe?.Vistoriador3Id,
                Vistoriador4Id = anteriorComEquipe?.Vistoriador4Id,
                AgendadoPorId = usuarioId,
                AgendadoEm = DateTime.UtcNow
            };

            _context.AgendamentosVistoria.Add(agendamento);
            await _context.SaveChangesAsync(); // necessário para obter o Id do agendamento

            // Primeira tentativa criada automaticamente junto com o agendamento
            var primeiraTentativa = new TentativaVistoria
            {
                AgendamentoId = agendamento.Id,
                NumeroTentativa = 1,
                DataHoraTentativa = dataHoraTentativa,
                Observacao = request.Observacao,
                RegistradoEm = DateTime.UtcNow
            };

            _context.TentativasVistoria.Add(primeiraTentativa);

            // Avança o status apenas se ainda estava em EM_AVALIACAO
            if (ocorrencia.Status == StatusOcorrencia.EM_AVALIACAO)
            {
                ocorrencia.Status = StatusOcorrencia.VISTORIA_SOLICITADA;
                ocorrencia.AtualizadoEm = DateTime.UtcNow;
            }

            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "Agendamento #{Numero} criado. Ocorrência {Protocolo} → VISTORIA_SOLICITADA. Turno: {Turno}",
                proximoNumero, ocorrencia.Protocolo, request.Turno);

            return await ObterAgendamentoDtoAsync(agendamento.Id);
        }

        public async Task<List<AgendamentoVistoriaDto>> ListarAgendamentosAsync(int ocorrenciaId)
        {
            var agendamentos = await _context.AgendamentosVistoria
                .Include(a => a.Vistoriador1)
                .Include(a => a.Vistoriador2)
                .Include(a => a.Vistoriador3)
                .Include(a => a.Vistoriador4)
                .Include(a => a.AgendadoPor)
                .Include(a => a.Tentativas)
                .Where(a => a.OcorrenciaId == ocorrenciaId)
                .OrderBy(a => a.Numero)
                .ToListAsync();

            return agendamentos.Select(MapearAgendamentoDto).ToList();
        }

        public async Task<AgendamentoVistoriaDto?> ObterAgendamentoPorIdAsync(int agendamentoId)
        {
            var agendamento = await _context.AgendamentosVistoria
                .Include(a => a.Vistoriador1)
                .Include(a => a.Vistoriador2)
                .Include(a => a.Vistoriador3)
                .Include(a => a.Vistoriador4)
                .Include(a => a.AgendadoPor)
                .Include(a => a.Tentativas)
                .FirstOrDefaultAsync(a => a.Id == agendamentoId);

            return agendamento == null ? null : MapearAgendamentoDto(agendamento);
        }

        public async Task<AgendamentoVistoriaDto> AdicionarTentativaAsync(
            int agendamentoId,
            AdicionarTentativaRequest request,
            int usuarioId)
        {
            var agendamento = await _context.AgendamentosVistoria
                .Include(a => a.Vistoriador1)
                .Include(a => a.Vistoriador2)
                .Include(a => a.Vistoriador3)
                .Include(a => a.Vistoriador4)
                .Include(a => a.AgendadoPor)
                .Include(a => a.Tentativas)
                .FirstOrDefaultAsync(a => a.Id == agendamentoId)
                ?? throw new InvalidOperationException($"Agendamento {agendamentoId} não encontrado.");

            if (agendamento.Status != StatusAgendamento.ATIVO)
                throw new InvalidOperationException(
                    $"Tentativas só podem ser adicionadas a agendamentos ATIVOS. " +
                    $"Status atual: {agendamento.Status}.");

            if (agendamento.Tentativas.Count >= MaxTentativas)
                throw new InvalidOperationException(
                    $"Limite de {MaxTentativas} tentativas atingido para este agendamento.");

            var novaTentativa = new TentativaVistoria
            {
                AgendamentoId = agendamentoId,
                NumeroTentativa = agendamento.Tentativas.Count + 1,
                DataHoraTentativa = request.DataHoraTentativa,
                Observacao = request.Observacao,
                RegistradoEm = DateTime.UtcNow
            };

            _context.TentativasVistoria.Add(novaTentativa);
            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "Tentativa {Num} adicionada ao agendamento {AgendamentoId}",
                novaTentativa.NumeroTentativa, agendamentoId);

            agendamento.Tentativas.Add(novaTentativa);
            return MapearAgendamentoDto(agendamento);
        }

        public async Task<AgendamentoVistoriaDto> AtribuirVistoriadoresAsync(
            int ocorrenciaId,
            int agendamentoId,
            AtribuirVistoriadoresRequest request,
            int usuarioId)
        {
            var agendamento = await _context.AgendamentosVistoria
                .Include(a => a.Vistoriador1)
                .Include(a => a.Vistoriador2)
                .Include(a => a.Vistoriador3)
                .Include(a => a.Vistoriador4)
                .Include(a => a.AgendadoPor)
                .Include(a => a.Tentativas)
                .FirstOrDefaultAsync(a => a.Id == agendamentoId && a.OcorrenciaId == ocorrenciaId)
                ?? throw new InvalidOperationException(
                    $"Agendamento {agendamentoId} não encontrado para a ocorrência {ocorrenciaId}.");

            if (agendamento.Status != StatusAgendamento.ATIVO)
                throw new InvalidOperationException(
                    $"Só é possível atribuir vistoriadores a agendamentos ATIVOS. Status atual: {agendamento.Status}.");

            // Valida a equipe designada (até 4 pessoas; apenas o 1º é obrigatório)
            var equipe = new (int? Id, int Numero)[]
            {
                (request.Vistoriador1Id, 1),
                (request.Vistoriador2Id, 2),
                (request.Vistoriador3Id, 3),
                (request.Vistoriador4Id, 4),
            };

            var idsInformados = equipe.Where(e => e.Id.HasValue).Select(e => e.Id!.Value).ToList();
            if (idsInformados.Count != idsInformados.Distinct().Count())
                throw new InvalidOperationException("A equipe não pode ter o mesmo vistoriador em mais de uma posição.");

            foreach (var (id, numero) in equipe)
                if (id.HasValue)
                    await ValidarVistoriadorAsync(id.Value, numero);

            agendamento.Vistoriador1Id = request.Vistoriador1Id;
            agendamento.Vistoriador2Id = request.Vistoriador2Id;
            agendamento.Vistoriador3Id = request.Vistoriador3Id;
            agendamento.Vistoriador4Id = request.Vistoriador4Id;

            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "Vistoriadores atribuídos ao agendamento {AgendamentoId} (ocorrência {OcorrenciaId}) pelo usuário {UsuarioId}",
                agendamentoId, ocorrenciaId, usuarioId);

            // Recarrega as referências para refletir os nomes/matrículas na resposta
            await _context.Entry(agendamento).Reference(a => a.Vistoriador1).LoadAsync();
            if (agendamento.Vistoriador2Id.HasValue)
                await _context.Entry(agendamento).Reference(a => a.Vistoriador2).LoadAsync();
            if (agendamento.Vistoriador3Id.HasValue)
                await _context.Entry(agendamento).Reference(a => a.Vistoriador3).LoadAsync();
            if (agendamento.Vistoriador4Id.HasValue)
                await _context.Entry(agendamento).Reference(a => a.Vistoriador4).LoadAsync();

            return MapearAgendamentoDto(agendamento);
        }

        public async Task ExcluirAgendamentoAsync(int ocorrenciaId, int agendamentoId, int usuarioId)
        {
            var agendamento = await _context.AgendamentosVistoria
                .Include(a => a.Tentativas)
                .FirstOrDefaultAsync(a => a.Id == agendamentoId && a.OcorrenciaId == ocorrenciaId)
                ?? throw new InvalidOperationException(
                    $"Agendamento {agendamentoId} não encontrado para a ocorrência {ocorrenciaId}.");

            _context.AgendamentosVistoria.Remove(agendamento);
            await _context.SaveChangesAsync();

            _logger.LogWarning(
                "Agendamento {AgendamentoId} removido da ocorrência {OcorrenciaId} pelo usuário {UsuarioId}",
                agendamentoId, ocorrenciaId, usuarioId);
        }

        // ═══════════════════════════════════════════════════════════════════════════
        // ETAPA 4 — VISTORIA PRESENCIAL
        // ═══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Término não pode ser anterior ao início. Igual é aceito.
        /// </summary>
        /// <remarks>
        /// A regra recusava término IGUAL ao início — e a tela, ao enviar no mesmo
        /// minuto em que o formulário abriu, mandava exatamente isso. Junto com a
        /// tela trocando o término pela hora do envio (sem editar), quem retomava um
        /// rascunho em outro dia, mais cedo que o início, era recusado sempre. A
        /// mensagem agora traz os dois horários, para a pessoa saber o que ajustar.
        /// A comparação é só de horário porque a vistoria acontece num único dia
        /// (DataVistoria); uma visita que atravesse a meia-noite não é representável.
        /// </remarks>
        private static void ValidarHorarios(TimeSpan inicio, TimeSpan termino)
        {
            if (termino < inicio)
                throw new InvalidOperationException(
                    $"O término da vistoria ({termino.Hours:00}:{termino.Minutes:00}) está antes do início " +
                    $"({inicio.Hours:00}:{inicio.Minutes:00}). " +
                    "Ajuste os horários e envie de novo.");
        }

        public async Task<VistoriaDto> RegistrarVistoriaAsync(
            int ocorrenciaId,
            RegistrarVistoriaRequest request,
            int usuarioId)
        {
            var ocorrencia = await _context.Ocorrencias
                .Where(o => o.DeletedAt == null)
                .FirstOrDefaultAsync(o => o.Id == ocorrenciaId)
                ?? throw new InvalidOperationException($"Ocorrência {ocorrenciaId} não encontrada.");

            if (ocorrencia.Status != StatusOcorrencia.VISTORIA_SOLICITADA)
                throw new InvalidOperationException(
                    $"A vistoria só pode ser registrada quando a ocorrência está VISTORIA_SOLICITADA. " +
                    $"Status atual: {ocorrencia.Status}.");

            ValidarHorarios(request.HorarioInicio, request.HorarioTermino);

            // Resolve o agendamento de origem: o informado, ou o ATIVO da ocorrência.
            // A equipe executora é derivada dos vistoriadores designados nele.
            var agendamentoOrigem = request.AgendamentoId.HasValue
                ? await _context.AgendamentosVistoria
                    .FirstOrDefaultAsync(a => a.Id == request.AgendamentoId.Value
                                           && a.OcorrenciaId == ocorrenciaId)
                  ?? throw new InvalidOperationException(
                        $"Agendamento {request.AgendamentoId} não encontrado para esta ocorrência.")
                : await _context.AgendamentosVistoria
                    .Where(a => a.OcorrenciaId == ocorrenciaId && a.Status == StatusAgendamento.ATIVO)
                    .OrderByDescending(a => a.Numero)
                    .FirstOrDefaultAsync()
                  ?? throw new InvalidOperationException(
                        "Não há agendamento ativo para esta ocorrência. Crie um agendamento antes de registrar a vistoria.");

            if (!agendamentoOrigem.Vistoriador1Id.HasValue)
                throw new InvalidOperationException(
                    "Atribua os vistoriadores ao agendamento antes de registrar a vistoria.");

            var totalMoradores = request.TotalMoradores
                ?? (request.NumeroAdultos + request.NumeroCriancas + request.NumeroIdosos + request.NumeroDeficientes);

            // Auto-incrementa o número da vistoria dentro da ocorrência
            var proximoNumero = await _context.Vistorias
                .Where(v => v.OcorrenciaId == ocorrenciaId)
                .MaxAsync(v => (int?)v.Numero) ?? 0;
            proximoNumero += 1;

            var vistoria = new Data.Entities.Tabelas.Ocorrencia.Vistoria
            {
                OcorrenciaId = ocorrenciaId,
                Numero = proximoNumero,
                AgendamentoId = agendamentoOrigem.Id,
                Vistoriador1Id = agendamentoOrigem.Vistoriador1Id.Value,
                Vistoriador2Id = agendamentoOrigem.Vistoriador2Id,
                Vistoriador3Id = agendamentoOrigem.Vistoriador3Id,
                Vistoriador4Id = agendamentoOrigem.Vistoriador4Id,
                DataVistoria = request.DataVistoria,
                HorarioInicio = request.HorarioInicio,
                HorarioTermino = request.HorarioTermino,
                DescricaoDoLocal = request.DescricaoDoLocal,
                CaracterizacaoDoLocal = request.CaracterizacaoDoLocal,
                Edificacao = request.Edificacao,
                Estrutura = request.Estrutura,
                NumeroMoradias = request.NumeroMoradias,
                NumeroComodos = request.NumeroComodos,
                NumeroPavimentos = request.NumeroPavimentos,
                NumeroMoradiasNoLote = request.NumeroMoradiasNoLote,
                PossuiUnidadeFamiliar = request.PossuiUnidadeFamiliar,
                NumeroAdultos = request.NumeroAdultos,
                NumeroCriancas = request.NumeroCriancas,
                NumeroIdosos = request.NumeroIdosos,
                NumeroDeficientes = request.NumeroDeficientes,
                TotalMoradores = totalMoradores,
                TipoRisco = request.TipoRisco,
                GrauRiscoEncontrado = request.GrauRiscoEncontrado,
                TipificacaoOcorrencia = request.TipificacaoOcorrencia,
                RegimeOcupacao = request.RegimeOcupacao,
                Motivacao = request.Motivacao,
                AreasAfetadas = request.AreasAfetadas,
                Interdicao = request.Interdicao,
                Remocao = request.Remocao,
                Orientacoes = request.Orientacoes,
                Observacoes = request.Observacoes,
                EncaminhamentosDeCampo = request.EncaminhamentosDeCampo,
                RegistradoPorId = usuarioId,
                RegistradoEm = DateTime.UtcNow,
                AtualizadoEm = DateTime.UtcNow
            };

            _context.Vistorias.Add(vistoria);

            // Marca o agendamento de origem como CONCLUIDO
            agendamentoOrigem.Status = StatusAgendamento.CONCLUIDO;

            ocorrencia.Status = StatusOcorrencia.VISTORIA_REALIZADA;
            ocorrencia.AtualizadoEm = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "Vistoria #{Numero} registrada. Ocorrência {Protocolo} → VISTORIA_REALIZADA",
                proximoNumero, ocorrencia.Protocolo);

            await _context.Entry(vistoria).Reference(v => v.RegistradoPor).LoadAsync();
            await _context.Entry(vistoria).Reference(v => v.Vistoriador1).LoadAsync();
            if (vistoria.Vistoriador2Id.HasValue)
                await _context.Entry(vistoria).Reference(v => v.Vistoriador2).LoadAsync();
            if (vistoria.Vistoriador3Id.HasValue)
                await _context.Entry(vistoria).Reference(v => v.Vistoriador3).LoadAsync();
            if (vistoria.Vistoriador4Id.HasValue)
                await _context.Entry(vistoria).Reference(v => v.Vistoriador4).LoadAsync();
            return MapearVistoriaDto(vistoria);
        }

        public async Task<List<VistoriaDto>> ListarVistoriasAsync(int ocorrenciaId)
        {
            var vistorias = await _context.Vistorias
                .Include(v => v.RegistradoPor)
                .Include(v => v.Vistoriador1)
                .Include(v => v.Vistoriador2)
                .Include(v => v.Vistoriador3)
                .Include(v => v.Vistoriador4)
                .Where(v => v.OcorrenciaId == ocorrenciaId)
                .OrderBy(v => v.Numero)
                .ToListAsync();

            return vistorias.Select(MapearVistoriaDto).ToList();
        }

        public async Task<VistoriaDto?> ObterVistoriaPorIdAsync(int vistoriaId)
        {
            var vistoria = await _context.Vistorias
                .Include(v => v.RegistradoPor)
                .Include(v => v.Vistoriador1)
                .Include(v => v.Vistoriador2)
                .Include(v => v.Vistoriador3)
                .Include(v => v.Vistoriador4)
                .FirstOrDefaultAsync(v => v.Id == vistoriaId);

            return vistoria == null ? null : MapearVistoriaDto(vistoria);
        }

        public async Task<VistoriaDto> AtualizarVistoriaPorIdAsync(
            int vistoriaId,
            RegistrarVistoriaRequest request,
            int usuarioId)
        {
            var vistoria = await _context.Vistorias
                .Include(v => v.RegistradoPor)
                .Include(v => v.Vistoriador1)
                .Include(v => v.Vistoriador2)
                .Include(v => v.Vistoriador3)
                .Include(v => v.Vistoriador4)
                .FirstOrDefaultAsync(v => v.Id == vistoriaId)
                ?? throw new InvalidOperationException(
                    $"Vistoria {vistoriaId} não encontrada. Use o endpoint de criação (POST).");

            ValidarHorarios(request.HorarioInicio, request.HorarioTermino);

            // A equipe executora não é alterada aqui — ela é definida na atribuição do agendamento.
            vistoria.DataVistoria = request.DataVistoria;
            vistoria.HorarioInicio = request.HorarioInicio;
            vistoria.HorarioTermino = request.HorarioTermino;
            vistoria.DescricaoDoLocal = request.DescricaoDoLocal;
            vistoria.CaracterizacaoDoLocal = request.CaracterizacaoDoLocal;
            vistoria.Edificacao = request.Edificacao;
            vistoria.Estrutura = request.Estrutura;
            vistoria.NumeroMoradias = request.NumeroMoradias;
            vistoria.NumeroComodos = request.NumeroComodos;
            vistoria.NumeroPavimentos = request.NumeroPavimentos;
            vistoria.NumeroMoradiasNoLote = request.NumeroMoradiasNoLote;
            vistoria.PossuiUnidadeFamiliar = request.PossuiUnidadeFamiliar;
            vistoria.NumeroAdultos = request.NumeroAdultos;
            vistoria.NumeroCriancas = request.NumeroCriancas;
            vistoria.NumeroIdosos = request.NumeroIdosos;
            vistoria.NumeroDeficientes = request.NumeroDeficientes;
            vistoria.TotalMoradores = request.TotalMoradores
                ?? (request.NumeroAdultos + request.NumeroCriancas + request.NumeroIdosos + request.NumeroDeficientes);
            vistoria.TipoRisco = request.TipoRisco;
            vistoria.GrauRiscoEncontrado = request.GrauRiscoEncontrado;
            vistoria.TipificacaoOcorrencia = request.TipificacaoOcorrencia;
            vistoria.RegimeOcupacao = request.RegimeOcupacao;
            vistoria.Motivacao = request.Motivacao;
            vistoria.AreasAfetadas = request.AreasAfetadas;
            vistoria.Interdicao = request.Interdicao;
            vistoria.Remocao = request.Remocao;
            vistoria.Orientacoes = request.Orientacoes;
            vistoria.Observacoes = request.Observacoes;
            vistoria.EncaminhamentosDeCampo = request.EncaminhamentosDeCampo;
            vistoria.AtualizadoEm = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            _logger.LogInformation("Vistoria {VistoriaId} atualizada", vistoriaId);

            return MapearVistoriaDto(vistoria);
        }

        // ═══════════════════════════════════════════════════════════════════════════
        // FOTOS DE CAMPO (FOTO_CAMPO → Fotos/Fotos_da_Vistoria)
        // ═══════════════════════════════════════════════════════════════════════════

        public async Task<int> AdicionarFotosCampoAsync(
            int ocorrenciaId,
            int vistoriaId,
            List<IFormFile> fotos,
            int usuarioId)
        {
            // Valida a vistoria e obtém o protocolo da ocorrência
            var vistoria = await _context.Vistorias
                .Include(v => v.Ocorrencia)
                .FirstOrDefaultAsync(v => v.Id == vistoriaId && v.OcorrenciaId == ocorrenciaId)
                ?? throw new InvalidOperationException(
                    $"Vistoria {vistoriaId} não encontrada para a ocorrência {ocorrenciaId}.");

            var protocolo = vistoria.Ocorrencia.Protocolo;

            var arquivosParaUpload = new List<(Stream FileStream, string FileName, TipoArquivo TipoArquivo)>();

            foreach (var foto in fotos)
            {
                var extensao = Path.GetExtension(foto.FileName);
                var nomeUnico = $"{TipoArquivo.FOTO_CAMPO}_{Guid.NewGuid()}{extensao}";
                var ms = new MemoryStream();
                await foto.CopyToAsync(ms);
                ms.Position = 0;
                arquivosParaUpload.Add((ms, nomeUnico, TipoArquivo.FOTO_CAMPO));
            }

            List<string> caminhos;
            try
            {
                // CriarEstruturaPastasAsync é idempotente — não recria pastas existentes
                await _storageService.CriarEstruturaPastasAsync(protocolo);
                caminhos = await _storageService.SalvarArquivosAsync(protocolo, arquivosParaUpload);
            }
            finally
            {
                foreach (var (stream, _, _) in arquivosParaUpload)
                    await stream.DisposeAsync();
            }

            foreach (var (caminhoRelativo, foto) in caminhos.Zip(fotos))
            {
                _context.Arquivos.Add(new Arquivo
                {
                    OcorrenciaId = ocorrenciaId,
                    NomeOriginal = foto.FileName,
                    TipoArquivo = TipoArquivo.FOTO_CAMPO.ToString(),
                    CaminhoRelativo = caminhoRelativo,
                    TamanhoBytes = foto.Length,
                    EnviadoPorUserId = usuarioId,
                    EnviadoEm = DateTime.UtcNow
                });
            }

            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "{Count} foto(s) de campo adicionadas à vistoria {VistoriaId} (ocorrência {Protocolo})",
                caminhos.Count, vistoriaId, protocolo);

            return caminhos.Count;
        }

        // ── Helpers ──────────────────────────────────────────────────────────────

        private async Task ValidarVistoriadorAsync(int vistoriadorId, int numero)
        {
            var usuario = await _context.Usuarios
                .FirstOrDefaultAsync(u => u.Id == vistoriadorId && u.Ativo)
                ?? throw new InvalidOperationException(
                    $"Vistoriador {numero} (ID {vistoriadorId}) não encontrado ou inativo.");

            if (usuario.TipoUsuario != TipoUsuario.VISTORIADOR && usuario.TipoUsuario != TipoUsuario.ADMIN)
                throw new InvalidOperationException(
                    $"Usuário {vistoriadorId} não tem permissão de vistoriador (tipo: {usuario.TipoUsuario}).");
        }

        private async Task<AgendamentoVistoriaDto> ObterAgendamentoDtoAsync(int agendamentoId)
        {
            var agendamento = await _context.AgendamentosVistoria
                .Include(a => a.Vistoriador1)
                .Include(a => a.Vistoriador2)
                .Include(a => a.Vistoriador3)
                .Include(a => a.Vistoriador4)
                .Include(a => a.AgendadoPor)
                .Include(a => a.Tentativas)
                .FirstAsync(a => a.Id == agendamentoId);

            return MapearAgendamentoDto(agendamento);
        }

        private static AgendamentoVistoriaDto MapearAgendamentoDto(AgendamentoVistoria a) => new()
        {
            Id = a.Id,
            Numero = a.Numero,
            Status = a.Status.ToString(),
            Data = a.Data,
            Turno = a.Turno?.ToString(),
            Vistoriador1Id = a.Vistoriador1Id,
            NomeVistoriador1 = a.Vistoriador1?.Nome,
            MatriculaVistoriador1 = a.Vistoriador1?.Matricula,
            Vistoriador2Id = a.Vistoriador2Id,
            NomeVistoriador2 = a.Vistoriador2?.Nome,
            MatriculaVistoriador2 = a.Vistoriador2?.Matricula,
            Vistoriador3Id = a.Vistoriador3Id,
            NomeVistoriador3 = a.Vistoriador3?.Nome,
            MatriculaVistoriador3 = a.Vistoriador3?.Matricula,
            Vistoriador4Id = a.Vistoriador4Id,
            NomeVistoriador4 = a.Vistoriador4?.Nome,
            MatriculaVistoriador4 = a.Vistoriador4?.Matricula,
            AgendadoPor = a.AgendadoPor.Nome,
            AgendadoEm = a.AgendadoEm,
            Tentativas = a.Tentativas
                .OrderBy(t => t.NumeroTentativa)
                .Select(t => new TentativaVistoriaDto
                {
                    Id = t.Id,
                    NumeroTentativa = t.NumeroTentativa,
                    DataHoraTentativa = t.DataHoraTentativa,
                    Observacao = t.Observacao
                }).ToList()
        };

        private static VistoriaDto MapearVistoriaDto(Data.Entities.Tabelas.Ocorrencia.Vistoria v) => new()
        {
            Id = v.Id,
            Numero = v.Numero,
            AgendamentoId = v.AgendamentoId,
            DataVistoria = v.DataVistoria,
            HorarioInicio = v.HorarioInicio,
            HorarioTermino = v.HorarioTermino,
            DescricaoDoLocal = v.DescricaoDoLocal,
            CaracterizacaoDoLocal = v.CaracterizacaoDoLocal,
            Edificacao = v.Edificacao,
            Estrutura = v.Estrutura,
            NumeroMoradias = v.NumeroMoradias,
            NumeroComodos = v.NumeroComodos,
            NumeroPavimentos = v.NumeroPavimentos,
            NumeroMoradiasNoLote = v.NumeroMoradiasNoLote,
            PossuiUnidadeFamiliar = v.PossuiUnidadeFamiliar,
            NumeroAdultos = v.NumeroAdultos,
            NumeroCriancas = v.NumeroCriancas,
            NumeroIdosos = v.NumeroIdosos,
            NumeroDeficientes = v.NumeroDeficientes,
            TotalMoradores = v.TotalMoradores,
            TipoRisco = v.TipoRisco,
            GrauRiscoEncontrado = v.GrauRiscoEncontrado,
            TipificacaoOcorrencia = v.TipificacaoOcorrencia,
            RegimeOcupacao = v.RegimeOcupacao,
            Motivacao = v.Motivacao,
            AreasAfetadas = v.AreasAfetadas,
            Interdicao = v.Interdicao,
            Remocao = v.Remocao,
            Orientacoes = v.Orientacoes,
            Observacoes = v.Observacoes,
            EncaminhamentosDeCampo = v.EncaminhamentosDeCampo,
            Vistoriador1Id = v.Vistoriador1Id,
            Vistoriador2Id = v.Vistoriador2Id,
            Vistoriador3Id = v.Vistoriador3Id,
            Vistoriador4Id = v.Vistoriador4Id,
            NomeVistoriador1 = v.Vistoriador1.Nome,
            MatriculaVistoriador1 = v.Vistoriador1.Matricula,
            NomeVistoriador2 = v.Vistoriador2?.Nome,
            MatriculaVistoriador2 = v.Vistoriador2?.Matricula,
            NomeVistoriador3 = v.Vistoriador3?.Nome,
            MatriculaVistoriador3 = v.Vistoriador3?.Matricula,
            NomeVistoriador4 = v.Vistoriador4?.Nome,
            MatriculaVistoriador4 = v.Vistoriador4?.Matricula,
            RegistradoPor = v.RegistradoPor.Nome,
            RegistradoEm = v.RegistradoEm
        };
    }
}
