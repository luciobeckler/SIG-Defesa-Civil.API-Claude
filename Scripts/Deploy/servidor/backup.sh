#!/usr/bin/env bash
#
# Backup do SIG Defesa Civil — roda NO SERVIDOR, todo dia pelo cron.
#
#   ~/ops/backup.sh              # diário: banco; aos domingos, também anexos e APKs
#   ~/ops/backup.sh --completo   # banco + anexos + APKs agora (antes de todo deploy)
#
# Até 03/12/2026 não havia backup automático: só dumps manuais antes de deploy,
# no mesmo disco, e um deles saiu VAZIO (20 bytes) sem ninguém perceber. Por
# isso cada etapa aqui confere o que gravou e falha alto (código ≠ 0, linha no
# log) em vez de deixar um arquivo inútil com cara de backup.
#
# Arquivos gerados levam o prefixo auto- de propósito: a retenção só apaga o
# que este script criou. Backups manuais em ~/backups nunca são tocados.
#
# Limite conhecido: tudo fica neste disco. Uma falha do disco leva o sistema e
# os backups juntos. A cópia externa depende de decisão do usuário sobre o
# destino (plano de segurança, S-03) — não pode ser nuvem pessoal (LGPD).
set -euo pipefail

B="$HOME/backups"
APP="$HOME/app"
ANEXOS_PAI="/var/sig-defesa-civil"
LOG="$B/backup.log"
TS="$(date +%Y%m%d-%H%M)"
COMPLETO=0; [ "${1:-}" = "--completo" ] && COMPLETO=1
[ "$(date +%u)" = 7 ] && COMPLETO=1

umask 077
mkdir -p "$B"; chmod 700 "$B"
registrar() { echo "$(date -Iseconds) $*" | tee -a "$LOG"; }
falhar() { registrar "ERRO: $*"; exit 1; }

# ── 1. Banco ─────────────────────────────────────────────────────────────────
# Formato custom (-Fc): comprimido e restaurável seletivamente com pg_restore.
DUMP="$B/auto-sig-$TS.dump"
docker exec app-db-1 pg_dump -U defesacivil -d defesacivil -Fc > "$DUMP" \
  || { rm -f "$DUMP"; falhar "pg_dump falhou"; }

tam=$(stat -c %s "$DUMP")
# O dump de 11/2026 tinha ~280 KB com 1.244 ocorrências. Abaixo de 100 KB, falhou no meio.
[ "$tam" -gt 100000 ] || { mv "$DUMP" "$DUMP.SUSPEITO"; falhar "dump com só ${tam} bytes — guardado como .SUSPEITO"; }
# Lista para arquivo, e não direto num `| grep -q`: com pipefail, o grep -q fecha
# o pipe ao achar a linha, o pg_restore morre de SIGPIPE e um dump bom seria
# acusado de falha.
docker exec -i app-db-1 pg_restore --list < "$DUMP" > "$B/.indice.tmp" \
  || { rm -f "$B/.indice.tmp"; falhar "pg_restore não consegue ler o dump"; }
grep -q "TABLE DATA public ocorrencias" "$B/.indice.tmp" \
  || { rm -f "$B/.indice.tmp"; falhar "o dump não contém os dados da tabela ocorrencias"; }
rm -f "$B/.indice.tmp"
registrar "banco: $(basename "$DUMP") ($((tam / 1024)) KB, íntegro)"

# ── 2. Anexos e APKs (semanal ou --completo) ────────────────────────────────
if [ "$COMPLETO" = 1 ]; then
  ANEXOS="$B/auto-arquivos-$TS.tar.gz"
  tar -czf "$ANEXOS" -C "$ANEXOS_PAI" arquivos || falhar "tar dos anexos falhou"
  tar -tzf "$ANEXOS" >/dev/null || falhar "tar dos anexos está corrompido"
  registrar "anexos: $(basename "$ANEXOS") ($(du -h "$ANEXOS" | cut -f1))"

  # Os APKs vivem em www/app e NÃO vêm no build do frontend: só existem aqui.
  if [ -d "$APP/www/app" ]; then
    APK="$B/auto-apk-$TS.tar.gz"
    tar -czf "$APK" -C "$APP/www" app || falhar "tar dos APKs falhou"
    registrar "apks: $(basename "$APK") ($(ls "$APP/www/app"/*.apk 2>/dev/null | wc -l) arquivos)"
  else
    registrar "AVISO: $APP/www/app não existe — APKs fora do lugar (ver S-29)"
  fi
fi

# ── 3. Retenção — só arquivos auto-* ────────────────────────────────────────
find "$B" -maxdepth 1 -name 'auto-sig-*.dump' -mtime +30 -delete
# O `|| true` dentro das chaves é necessário: sem nenhum arquivo do padrão, o ls
# sai com 2, o pipefail propaga e o script aborta aqui — antes de registrar o
# ultimo_backup_ok, transformando um backup bom em falso alarme.
for padrao in 'auto-arquivos-*.tar.gz' 'auto-apk-*.tar.gz'; do
  { ls -1t "$B"/$padrao 2>/dev/null || true; } | tail -n +5 | xargs -r rm -f --
done
chmod 600 "$B"/auto-* 2>/dev/null || true

# Para o monitoramento (S-20): quando foi o último backup que deu certo.
date -Iseconds > "$B/ultimo_backup_ok"
