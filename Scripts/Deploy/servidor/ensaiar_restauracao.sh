#!/usr/bin/env bash
#
# Ensaio de restauração — prova que um dump serve, sem tocar em produção.
#
#   ~/ops/ensaiar_restauracao.sh [arquivo.dump]   # padrão: o auto-sig mais recente
#
# Sobe um PostgreSQL descartável (mesma imagem do banco de produção, sem porta
# publicada, sem volume), restaura o dump nele e compara a contagem de linhas
# das tabelas principais com a produção. Ao sair, o contêiner é removido.
#
# Backup que nunca foi restaurado é hipótese. Rodar após mudanças de schema e
# uma vez por mês.
set -euo pipefail

DUMP="${1:-$(ls -1t "$HOME"/backups/auto-sig-*.dump 2>/dev/null | head -1)}"
[ -s "$DUMP" ] || { echo "ERRO: nenhum dump para ensaiar"; exit 1; }
IMG="$(docker inspect app-db-1 --format '{{.Config.Image}}')"
NOME="ensaio-restauracao-$$"

trap 'docker rm -f "$NOME" >/dev/null 2>&1 || true' EXIT
docker run -d --name "$NOME" -e POSTGRES_PASSWORD=ensaio -e POSTGRES_DB=ensaio "$IMG" >/dev/null
for _ in $(seq 1 30); do docker exec "$NOME" pg_isready -U postgres >/dev/null 2>&1 && break; sleep 1; done

docker exec -i "$NOME" pg_restore -U postgres -d ensaio --no-owner --no-privileges < "$DUMP" 2>/tmp/ensaio.err \
  || { echo "AVISO: pg_restore reportou mensagens:"; tail -3 /tmp/ensaio.err; }

echo "dump: $(basename "$DUMP")"
printf '%-24s %10s %10s\n' tabela producao restaurado
falhou=0
for t in ocorrencias vistorias agendamentos_vistoria arquivos usuarios log_acesso_lgpd; do
  p=$(docker exec app-db-1 psql -U defesacivil -d defesacivil -tAc "select count(*) from $t")
  r=$(docker exec "$NOME" psql -U postgres -d ensaio -tAc "select count(*) from $t" 2>/dev/null || echo ERRO)
  marca=""; [ "$p" = "$r" ] || { marca="  <- difere"; falhou=1; }
  printf '%-24s %10s %10s%s\n' "$t" "$p" "$r" "$marca"
done

# Diferença pequena pode ser legítima (gente usando o sistema depois do dump);
# tabela vazia ou ERRO na restauração, não.
if [ "$falhou" = 1 ]; then
  echo "Há diferenças: se for poucas linhas e o dump não for de agora, é uso normal. ERRO ou zero, não."
fi
