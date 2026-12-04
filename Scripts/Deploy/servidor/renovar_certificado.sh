#!/usr/bin/env bash
#
# Renovação do certificado HTTPS — roda todo dia pelo cron, NO SERVIDOR.
#
# Instalado em ~/acme pelo emitir_certificado.sh; o cron é ligado pelo
# ativar_https.sh. Na maioria dos dias não faz nada: o acme.sh só renova
# quando faltam menos de 30 dias para vencer.
#
# A regra é nunca derrubar o que está funcionando:
#   • certificado novo só vai ao nginx se passar no validar_certificado.sh
#     (inclusive a simulação do Android 7.0);
#   • antes do reload, `nginx -t`; se reprovar, o certificado anterior volta e
#     o nginx segue com ele;
#   • qualquer falha fica em ~/acme/renovacao.log e sai com código ≠ 0.
#
# Validade restante do certificado EM USO vai para ~/acme/dias_restantes,
# para o monitoramento ler (plano de segurança, S-20). Abaixo de 20 dias,
# registra ALERTA — com renovação a partir de 30, isso significa que ela
# vem falhando há pelo menos 10 dias.
set -uo pipefail

ACME="$HOME/acme"
CERTS="/var/sig-defesa-civil/certs"
NGINX="app-nginx-1"
LOG="$ACME/renovacao.log"
IMG="$(cat "$ACME/imagem.txt")"

registrar() { echo "$(date -Iseconds) $*" >> "$LOG"; }

# Log não cresce sem teto: acima de 1 MB, mantém as últimas 2000 linhas.
if [ -f "$LOG" ] && [ "$(stat -c %s "$LOG")" -gt 1048576 ]; then
  tail -n 2000 "$LOG" > "$LOG.tmp" && mv "$LOG.tmp" "$LOG"
fi

hash_saida() { sha256sum "$ACME/saida/fullchain.pem" 2>/dev/null | cut -c1-64; }
antes="$(hash_saida)"

# ── 1. acme.sh decide se é hora de renovar ─────────────────────────────────
if ! docker run --rm --user "$(id -u):$(id -g)" --env-file "$ACME/acme.env" \
       -v "$ACME/estado:/acme.sh" -v "$ACME/saida:/saida" \
       "$IMG" --cron >> "$LOG" 2>&1; then
  registrar "ERRO: acme.sh --cron falhou (detalhes acima). Certificado em uso mantido."
  falhou=1
fi

# ── 2. Mudou? Valida, instala, testa, recarrega ────────────────────────────
if [ "$(hash_saida)" != "$antes" ]; then
  registrar "certificado novo emitido — validando"
  if ! "$ACME/validar_certificado.sh" "$ACME/saida/fullchain.pem" "$ACME/saida/privkey.pem" >> "$LOG" 2>&1; then
    registrar "ERRO: certificado novo REPROVADO. Em uso: o anterior, intocado."
    falhou=1
  else
    # Diretório de certificados é de root; o contêiner escreve por ele.
    # Guarda o par atual como .anterior antes de sobrescrever.
    docker run --rm --user 0 --entrypoint sh \
      -v "$ACME/saida:/origem:ro" -v "$CERTS:/destino" "$IMG" -c '
        set -e
        [ -f /destino/fullchain.pem ] && cp -p /destino/fullchain.pem /destino/fullchain.pem.anterior
        [ -f /destino/privkey.pem ]   && cp -p /destino/privkey.pem   /destino/privkey.pem.anterior
        cp /origem/fullchain.pem /destino/fullchain.pem
        cp /origem/privkey.pem   /destino/privkey.pem
        chmod 644 /destino/fullchain.pem; chmod 600 /destino/privkey.pem' >> "$LOG" 2>&1

    if docker exec "$NGINX" nginx -t >> "$LOG" 2>&1; then
      docker exec "$NGINX" nginx -s reload >> "$LOG" 2>&1
      registrar "renovado e recarregado no nginx"
    else
      registrar "ERRO: nginx -t reprovou com o certificado novo — restaurando o anterior"
      docker run --rm --user 0 --entrypoint sh -v "$CERTS:/destino" "$IMG" -c '
        cp -p /destino/fullchain.pem.anterior /destino/fullchain.pem
        cp -p /destino/privkey.pem.anterior   /destino/privkey.pem' >> "$LOG" 2>&1
      docker exec "$NGINX" nginx -t >> "$LOG" 2>&1 && docker exec "$NGINX" nginx -s reload >> "$LOG" 2>&1
      falhou=1
    fi
  fi
fi

# ── 3. Validade do que está EM USO ─────────────────────────────────────────
if [ -f "$CERTS/fullchain.pem" ]; then
  fim=$(date -d "$(openssl x509 -in "$CERTS/fullchain.pem" -noout -enddate | cut -d= -f2)" +%s)
  dias=$(( (fim - $(date +%s)) / 86400 ))
  echo "$dias" > "$ACME/dias_restantes"
  if [ "$dias" -lt 20 ]; then
    registrar "ALERTA: certificado em uso vence em $dias dias — a renovação vem falhando"
    falhou=1
  fi
fi

exit "${falhou:-0}"
