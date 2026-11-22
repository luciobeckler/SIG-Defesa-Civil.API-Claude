#!/usr/bin/env bash
#
# Deploy da leva de outubro/2026 em produção.
#
#   bash Scripts/Deploy/deploy_producao.sh [host]
#
# Sobe: referência obrigatória, caracterização/regime multivalorados, conversor
# da fila offline, export em Excel e o modelo de relatório de 2026.
#
# ⚠️ Este deploy NÃO apaga o banco. O roteiro antigo do HANDOFF usava
# `docker compose down -v`, que era uma decisão pontual para recarregar os dados
# normalizados. Produção hoje tem ~1244 ocorrências, e a migration desta leva
# (CaracterizacaoERegimeMultivalorados) foi escrita com cláusula USING
# justamente para converter text→text[] preservando o que já está gravado.
#
# Para no primeiro erro: um passo que falha não deixa o seguinte rodar.
set -euo pipefail

HOST="${1:-luciobeckler@192.168.8.15}"
CHAVE="$HOME/.ssh/id_ed25519_sig"
REPO_LOCAL="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
FRONT_LOCAL="$REPO_LOCAL/../sig-defesa-civil-frontend"
TEMPLATE_LOCAL="/c/Users/lucio/Desktop/TCC/Arquivos/Relatório de vistoria - Modelo Oficial.docx"
TEMPLATE_NOME="Relatório de vistoria - Modelo Oficial.docx"
APP="/home/luciobeckler/app"
ARQUIVOS="/var/sig-defesa-civil/arquivos"
SELO="$(date +%Y%m%d-%H%M)"

# Produção não usa os mesmos nomes do ambiente local: o serviço é `db` (não
# `postgres`), e o usuário e o banco são `defesacivil` (não `postgres` /
# `sig-defesa-civil`). Errar aqui faz o pg_dump sair vazio.
PG_SERVICO="db"
PG_USUARIO="defesacivil"
PG_BANCO="defesacivil"

sr() { ssh -i "$CHAVE" -o ConnectTimeout=15 -o BatchMode=yes "$HOST" "$@"; }
etapa() { printf '\n\033[1m── %s\033[0m\n' "$1"; }

# ── 0. Pré-checagens ────────────────────────────────────────────────────────
etapa "0/7  Pré-checagens"
sr "echo conectado" >/dev/null
echo "  SSH ok em $HOST"
[ -f "$FRONT_LOCAL/www/index.html" ] || { echo "  ERRO: www/ não construído. Rode 'npm run build' no frontend."; exit 1; }
BUNDLE="$(ls -1 "$FRONT_LOCAL/www" | grep -E '^main-.*\.js$' | head -1)"
echo "  bundle local: $BUNDLE"
[ -f "$TEMPLATE_LOCAL" ] || { echo "  ERRO: template não encontrado em $TEMPLATE_LOCAL"; exit 1; }
python -c "
import sys, zipfile, xml.etree.ElementTree as ET, re, html
p = sys.argv[1]
with zipfile.ZipFile(p) as z:
    assert z.testzip() is None
    x = z.read('word/document.xml').decode('utf-8'); ET.fromstring(x)
n = len(set(re.findall(r'<<[A-Z0-9_]+>>', html.unescape(x))))
assert n >= 25, f'template com apenas {n} marcadores'
print(f'  template ok: {n} marcadores, XML válido')
" "$TEMPLATE_LOCAL"

# ── 1. Backup — antes de qualquer alteração ─────────────────────────────────
etapa "1/7  Backup do banco e dos arquivos"
sr "set -e
  mkdir -p ~/backups
  docker compose -f $APP/docker-compose.yml exec -T $PG_SERVICO \
    pg_dump -U $PG_USUARIO $PG_BANCO | gzip > ~/backups/sig-$SELO.sql.gz
  tar czf ~/backups/arquivos-$SELO.tar.gz -C $(dirname $ARQUIVOS) $(basename $ARQUIVOS)
  ls -lh ~/backups/sig-$SELO.sql.gz ~/backups/arquivos-$SELO.tar.gz"
# Um dump que sai pequeno demais é dump que falhou no meio.
TAM=$(sr "stat -c%s ~/backups/sig-$SELO.sql.gz")
[ "$TAM" -gt 50000 ] || { echo "  ERRO: dump com apenas ${TAM}B — abortando antes de mexer em produção."; exit 1; }
echo "  backup validado (${TAM}B comprimidos)"

# ── 2. Frontend ─────────────────────────────────────────────────────────────
# O www/ do servidor guarda também a pasta do APK, que não está no build.
etapa "2/7  Frontend (preservando a pasta do APK)"
sr "set -e
  [ -d $APP/www/app ] && cp -r $APP/www/app /tmp/app-apk-$SELO || true
  rm -rf $APP/www.anterior && mv $APP/www $APP/www.anterior"
scp -i "$CHAVE" -q -r "$FRONT_LOCAL/www" "$HOST:$APP/www"
sr "set -e
  [ -d /tmp/app-apk-$SELO ] && cp -r /tmp/app-apk-$SELO $APP/www/app || true
  ls $APP/www/ | head -5
  [ -d $APP/www/app ] && echo '  pasta do APK preservada' || echo '  AVISO: sem pasta de APK'"

# ── 3. Template do relatório ────────────────────────────────────────────────
# Vive fora do repositório: git pull não o atualiza.
etapa "3/7  Template do relatório"
# Sem sudo de propósito: a pasta templates pertence ao usuário do deploy, e o
# sudo deste servidor pede senha (não há como respondê-la em sessão automática).
sr "set -e
  mkdir -p $ARQUIVOS/templates
  if [ -f '$ARQUIVOS/templates/$TEMPLATE_NOME' ]; then
    cp '$ARQUIVOS/templates/$TEMPLATE_NOME' ~/backups/template-$SELO.docx
    echo '  modelo anterior salvo em ~/backups/template-$SELO.docx'
  fi"
scp -i "$CHAVE" -q "$TEMPLATE_LOCAL" "$HOST:/tmp/template-novo.docx"
sr "set -e
  mv /tmp/template-novo.docx '$ARQUIVOS/templates/$TEMPLATE_NOME'
  ls -lh '$ARQUIVOS/templates/$TEMPLATE_NOME'"

# ── 4. Código ───────────────────────────────────────────────────────────────
etapa "4/7  git pull"
sr "set -e
  cd $APP
  git fetch --quiet origin
  git log --oneline -1 HEAD  | sed 's/^/  antes:  /'
  git pull --ff-only origin master
  git log --oneline -1 HEAD  | sed 's/^/  depois: /'"

# ── 5. Rebuild da API ───────────────────────────────────────────────────────
# As migrations e a recriação das views de BI acontecem no startup da API.
etapa "5/7  Rebuild da API"
sr "cd $APP && docker compose up -d --build api"
echo "  aguardando a API responder..."
for i in $(seq 1 40); do
  if sr "curl -sf -o /dev/null -m 5 http://127.0.0.1:8081/api/v1/ocorrencias?pagina=1" 2>/dev/null; then
    echo "  API no ar"; break
  fi
  [ "$i" = 40 ] && { echo "  ERRO: API não respondeu. Logs:"; sr "cd $APP && docker compose logs --tail=40 api"; exit 1; }
  sleep 6
done

# ── 6. Conferência ──────────────────────────────────────────────────────────
etapa "6/7  Conferência"
sr "cd $APP && docker compose logs api --tail=200 | grep -iE 'Applying migration|No migrations|Views de BI' | tail -5"
# O '< /dev/null' em cada exec é essencial: sem ele o `docker compose exec -T`
# consome o resto do script pela entrada padrão e a conferência sai truncada.
sr "set -e
  cd $APP
  P() { docker compose exec -T $PG_SERVICO psql -U $PG_USUARIO -d $PG_BANCO -At -c \"\$1\" < /dev/null; }
  P \"SELECT 'ocorrencias: '||count(*) FROM ocorrencias\"
  P \"SELECT 'vistorias: '||count(*) FROM vistorias\"
  P \"SELECT 'tipo de CaracterizacaoDoLocal: '||data_type FROM information_schema.columns
       WHERE table_name='vistorias' AND column_name='CaracterizacaoDoLocal'\"
  P \"SELECT 'tipo de RegimeOcupacao: '||data_type FROM information_schema.columns
       WHERE table_name='vistorias' AND column_name='RegimeOcupacao'\"
  P \"SELECT 'caracterizacao preservada (era 22): '||count(*) FROM vistorias
       WHERE array_length(\\\\\"CaracterizacaoDoLocal\\\\\", 1) > 0\"
  P \"SELECT 'regime preservado (era 1072): '||count(*) FROM vistorias
       WHERE array_length(\\\\\"RegimeOcupacao\\\\\", 1) > 0\"
  P \"SELECT 'views de BI (eram 16): '||count(*) FROM information_schema.views
       WHERE table_name LIKE 'vw_bi_%'\""

etapa "7/7  Fora do servidor"
echo "  Bundle servido: $BUNDLE"
echo "  Confira no navegador: http://179.106.96.58:8081/"
echo
echo "  APK 1.6 NÃO foi publicada: a chave de assinatura se perdeu junto com a"
echo "  pasta do projeto. Um APK com chave nova não instala por cima da 1.5."
echo
printf '\033[1mDeploy concluído. Backups em ~/backups/*-%s.*\033[0m\n' "$SELO"
