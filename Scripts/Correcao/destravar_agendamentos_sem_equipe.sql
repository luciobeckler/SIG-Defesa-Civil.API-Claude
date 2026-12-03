-- ============================================================================
-- Destrava as ocorrências em VISTORIA_SOLICITADA que não aceitam o registro
-- da vistoria (Etapa 4).
--
-- CONTEXTO
-- --------
-- `RegistrarVistoriaAsync` recusa a vistoria quando o agendamento ATIVO não
-- tem vistoriador principal ("Atribua os vistoriadores ao agendamento antes
-- de registrar a vistoria"). Duas causas acumularam registros travados:
--
--   1. `AgendarAsync` criava cada novo agendamento como ATIVO sem encerrar o
--      anterior. Com mais de um ATIVO, a tela e a API escolhiam registros
--      diferentes — a listagem vem por Numero crescente e a tela pegava o
--      primeiro ATIVO, enquanto a API usa o de maior Numero. Quando o antigo
--      tinha equipe e o novo não, o botão "Registrar Vistoria" aparecia e o
--      POST morria em 422, com o app anunciando "Salvo localmente".
--
--   2. O agendamento nasce sem equipe, e a atribuição é um passo separado que
--      pode ser esquecido.
--
-- O código já foi corrigido: agora só existe um ATIVO por ocorrência e o
-- re-agendamento herda a equipe do ciclo anterior. Este script conserta o que
-- ficou para trás no banco.
--
-- SEGURANÇA
-- ---------
-- • Roda inteiro em uma transação e **não** faz COMMIT: termina em ROLLBACK.
--   Confira a saída e só então troque o ROLLBACK final por COMMIT.
-- • Idempotente: rodar de novo depois do COMMIT não muda mais nada.
-- • Não apaga linha nenhuma. Só muda `Status` de agendamento redundante e
--   preenche `Vistoriador*Id` que estavam nulos.
-- • Não inventa equipe: onde nunca houve vistoriador atribuído, o script
--   deixa como está e lista os protocolos para atribuição manual.
--
-- USO
--   psql "$CONN" -f destravar_agendamentos_sem_equipe.sql
-- ============================================================================

\timing on
BEGIN;

-- ── 1. Antes: quadro geral ──────────────────────────────────────────────────
\echo '== ANTES =================================================='

-- `vigente` = o agendamento ATIVO de maior Numero: exatamente o que
-- RegistrarVistoriaAsync escolhe. É sobre ele que a baixa passa ou falha.
WITH aguardando AS (
    SELECT "Id" FROM ocorrencias
    WHERE "Status" = 'VISTORIA_SOLICITADA' AND "DeletedAt" IS NULL
),
vigente AS (
    SELECT DISTINCT ON (a."OcorrenciaId")
           a."OcorrenciaId", a."Id", a."Vistoriador1Id"
    FROM agendamentos_vistoria a
    JOIN aguardando o ON o."Id" = a."OcorrenciaId"
    WHERE a."Status" = 'ATIVO'
    ORDER BY a."OcorrenciaId", a."Numero" DESC
),
ativos_por_ocorrencia AS (
    SELECT a."OcorrenciaId", count(*) AS ativos
    FROM agendamentos_vistoria a
    JOIN aguardando o ON o."Id" = a."OcorrenciaId"
    WHERE a."Status" = 'ATIVO'
    GROUP BY a."OcorrenciaId"
)
SELECT
    (SELECT count(*) FROM ativos_por_ocorrencia WHERE ativos > 1)          AS ocorrencias_com_multiplos_ativos,
    count(*) FILTER (WHERE v."Vistoriador1Id" IS NOT NULL)                 AS prontas_para_baixa,
    count(*) FILTER (WHERE v."Vistoriador1Id" IS NULL)                     AS travadas
FROM vigente v;

-- ── 2. Um único ciclo ATIVO por ocorrência ──────────────────────────────────
-- Mantém o de maior Numero (o que a API usa) e cancela os ATIVO anteriores.
-- Os cancelados seguem no histórico, com suas tentativas.
\echo '== Cancelando agendamentos ATIVO redundantes =============='

WITH vigente AS (
    SELECT "OcorrenciaId", max("Numero") AS numero_vigente
    FROM agendamentos_vistoria
    WHERE "Status" = 'ATIVO'
    GROUP BY "OcorrenciaId"
)
UPDATE agendamentos_vistoria a
SET "Status" = 'CANCELADO'
FROM vigente v
WHERE a."OcorrenciaId" = v."OcorrenciaId"
  AND a."Status"       = 'ATIVO'
  AND a."Numero"      <> v.numero_vigente;

-- ── 3. Herda a equipe para o agendamento vigente ────────────────────────────
-- Doador: o agendamento de maior Numero da mesma ocorrência que tenha
-- vistoriador principal — inclusive um que acabou de ser cancelado acima,
-- que é justamente onde a equipe costuma estar.
\echo '== Herdando equipe do ciclo anterior ======================'

WITH doador AS (
    SELECT DISTINCT ON (a."OcorrenciaId")
           a."OcorrenciaId",
           a."Vistoriador1Id", a."Vistoriador2Id",
           a."Vistoriador3Id", a."Vistoriador4Id"
    FROM agendamentos_vistoria a
    WHERE a."Vistoriador1Id" IS NOT NULL
    ORDER BY a."OcorrenciaId", a."Numero" DESC
)
UPDATE agendamentos_vistoria alvo
SET "Vistoriador1Id" = d."Vistoriador1Id",
    "Vistoriador2Id" = d."Vistoriador2Id",
    "Vistoriador3Id" = d."Vistoriador3Id",
    "Vistoriador4Id" = d."Vistoriador4Id"
FROM doador d
WHERE alvo."OcorrenciaId"   = d."OcorrenciaId"
  AND alvo."Status"         = 'ATIVO'
  AND alvo."Vistoriador1Id" IS NULL;

-- ── 4. Depois: o que foi resolvido ──────────────────────────────────────────
\echo '== DEPOIS ================================================='

SELECT
    count(*)                                        AS ocorrencias_aguardando_vistoria,
    count(*) FILTER (WHERE a."Vistoriador1Id" IS NOT NULL) AS prontas_para_baixa,
    count(*) FILTER (WHERE a."Vistoriador1Id" IS NULL)     AS ainda_travadas
FROM ocorrencias o
JOIN agendamentos_vistoria a
  ON a."OcorrenciaId" = o."Id" AND a."Status" = 'ATIVO'
WHERE o."Status" = 'VISTORIA_SOLICITADA'
  AND o."DeletedAt" IS NULL;

-- ── 5. O que exige decisão humana ───────────────────────────────────────────
-- Nunca houve equipe atribuída em nenhum ciclo destas ocorrências. Ninguém
-- pode escolher a equipe por elas: a atribuição é pela tela da ocorrência
-- (Etapa 3 → "Atribuir vistoriadores") ou pela agenda.
\echo '== Precisam de atribuicao manual (protocolo, agendamento) =='

SELECT o."Protocolo", a."Id" AS agendamento, a."Numero", a."Data", a."Turno"
FROM ocorrencias o
JOIN agendamentos_vistoria a
  ON a."OcorrenciaId" = o."Id" AND a."Status" = 'ATIVO'
WHERE o."Status" = 'VISTORIA_SOLICITADA'
  AND o."DeletedAt" IS NULL
  AND a."Vistoriador1Id" IS NULL
ORDER BY o."Protocolo";

-- ============================================================================
-- Troque por COMMIT depois de conferir a saída acima.
-- ============================================================================
ROLLBACK;
