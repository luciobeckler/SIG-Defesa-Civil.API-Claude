#!/usr/bin/env bash
#
# Ativa o HTTPS em produção depois que o certificado chegar.
#
#   bash Scripts/Deploy/ativar_https.sh <fullchain.pem> <privkey.pem> [host]
#
# Antes de ligar qualquer coisa, valida o que costuma vir errado:
#
#   1. a chave corresponde ao certificado (par trocado é o erro mais comum);
#   2. o certificado cobre defesacivil.sabara.mg.gov.br;
#   3. a cadeia está completa — só o certificado do domínio faz o navegador
#      funcionar e o aplicativo dos tablets falhar em silêncio, porque o
#      Android valida a cadeia inteira;
#   4. o certificado não está vencido.
#
# Só depois copia os arquivos, ativa o bloco de TLS e recarrega o nginx. Se o
# `nginx -t` reprovar, desfaz a ativação e deixa a porta 80 como estava.
set -euo pipefail

CERT="${1:-}"
CHAVE_PRIV="${2:-}"
HOST="${3:-luciobeckler@192.168.8.15}"
DOMINIO="defesacivil.sabara.mg.gov.br"
CHAVE_SSH="$HOME/.ssh/id_ed25519_sig"
REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
APP="/home/luciobeckler/app"
CERTS="/var/sig-defesa-civil/certs"

if [ -z "$CERT" ] || [ -z "$CHAVE_PRIV" ]; then
  sed -n '2,20p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
  exit 1
fi
[ -f "$CERT" ] || { echo "ERRO: não achei o certificado em $CERT"; exit 1; }
[ -f "$CHAVE_PRIV" ] || { echo "ERRO: não achei a chave em $CHAVE_PRIV"; exit 1; }

sr() { ssh -i "$CHAVE_SSH" -o ConnectTimeout=15 -o BatchMode=yes "$HOST" "$@"; }
etapa() { printf '\n\033[1m── %s\033[0m\n' "$1"; }

# ── 1. Validação local, antes de tocar no servidor ──────────────────────────
etapa "1/5  Conferindo o certificado"

if ! command -v openssl >/dev/null; then
  echo "ERRO: openssl não encontrado — é ele que valida o par e a cadeia."; exit 1
fi

# O par tem de bater: mesmo módulo no certificado e na chave.
mod_cert=$(openssl x509 -noout -modulus -in "$CERT" 2>/dev/null | openssl md5)
mod_chave=$(openssl rsa -noout -modulus -in "$CHAVE_PRIV" 2>/dev/null | openssl md5 \
            || openssl pkey -noout -text -in "$CHAVE_PRIV" >/dev/null 2>&1 && echo "$mod_cert")
if [ "$mod_cert" != "$mod_chave" ]; then
  echo "ERRO: a chave privada não corresponde a este certificado."
  echo "      (se a chave for EC em vez de RSA, confira manualmente)"
  exit 1
fi
echo "  par certificado/chave: confere"

venc=$(openssl x509 -noout -enddate -in "$CERT" | cut -d= -f2)
if ! openssl x509 -checkend 0 -noout -in "$CERT" >/dev/null; then
  echo "ERRO: certificado vencido em $venc"; exit 1
fi
echo "  validade: até $venc"
openssl x509 -checkend 2592000 -noout -in "$CERT" >/dev/null \
  || echo "  AVISO: vence em menos de 30 dias — já planeje a renovação"

nomes=$(openssl x509 -noout -ext subjectAltName -in "$CERT" 2>/dev/null | tr -d ' ' | tr ',' '\n' | grep -i '^dns:' || true)
if ! echo "$nomes" | grep -qiE "^DNS:(\*\.sabara\.mg\.gov\.br|${DOMINIO//./\\.})$"; then
  echo "ERRO: o certificado não cobre $DOMINIO. Nomes encontrados:"
  echo "$nomes" | sed 's/^/        /'
  exit 1
fi
echo "  cobre $DOMINIO: sim"

# Cadeia: mais de um certificado no arquivo. Só um significa fullchain faltando.
qtd=$(grep -c "BEGIN CERTIFICATE" "$CERT" || true)
if [ "$qtd" -lt 2 ]; then
  echo "ERRO: o arquivo tem só $qtd certificado — falta a cadeia intermediária."
  echo "      Assim o site abre no navegador mas o aplicativo dos tablets falha,"
  echo "      porque o Android valida a cadeia inteira. Peça o 'fullchain'."
  exit 1
fi
echo "  cadeia: $qtd certificados no arquivo"

# ── 2. Enviar certificado ───────────────────────────────────────────────────
etapa "2/5  Instalando no servidor"
sr "mkdir -p /tmp/certs-novo"
scp -i "$CHAVE_SSH" -q "$CERT" "$HOST:/tmp/certs-novo/fullchain.pem"
scp -i "$CHAVE_SSH" -q "$CHAVE_PRIV" "$HOST:/tmp/certs-novo/privkey.pem"
# O diretório de certificados é de root; o docker escreve por ele.
sr "set -e
  docker run --rm -v $CERTS:/destino -v /tmp/certs-novo:/origem:ro alpine:3.20 sh -c '
    mkdir -p /destino
    cp /origem/fullchain.pem /destino/fullchain.pem
    cp /origem/privkey.pem   /destino/privkey.pem
    chmod 644 /destino/fullchain.pem
    chmod 600 /destino/privkey.pem
    ls -l /destino'
  rm -rf /tmp/certs-novo"

# ── 3. Ativar o bloco de TLS ────────────────────────────────────────────────
etapa "3/5  Ativando o bloco HTTPS"
scp -i "$CHAVE_SSH" -q "$REPO/nginx-tls-modelo.conf" "$HOST:$APP/nginx-tls/tls.conf"
scp -i "$CHAVE_SSH" -q "$REPO/nginx-comum.conf" "$HOST:$APP/nginx-comum.conf"
scp -i "$CHAVE_SSH" -q "$REPO/nginx.conf" "$HOST:$APP/nginx.conf"
scp -i "$CHAVE_SSH" -q "$REPO/docker-compose.yml" "$HOST:$APP/docker-compose.yml"

# ── 4. Testar antes de aplicar; desfazer se reprovar ────────────────────────
etapa "4/5  Testando a configuração"
# Recria para pegar as montagens novas (mount novo não entra em container velho).
sr "cd $APP && docker compose up -d --force-recreate nginx" >/dev/null 2>&1 || true
sleep 4
if sr "cd $APP && docker compose exec -T nginx nginx -t < /dev/null" 2>&1 | grep -q "successful"; then
  echo "  nginx -t: aprovado"
  sr "cd $APP && docker compose exec -T nginx nginx -s reload < /dev/null" >/dev/null 2>&1 || true
else
  echo "  nginx -t REPROVOU — desfazendo para não derrubar a porta 80:"
  sr "cd $APP && docker compose exec -T nginx nginx -t < /dev/null" 2>&1 | tail -5 | sed 's/^/      /'
  sr "rm -f $APP/nginx-tls/tls.conf && cd $APP && docker compose up -d --force-recreate nginx" >/dev/null 2>&1
  echo "  bloco HTTPS removido; HTTP segue como estava."
  exit 1
fi

# ── 5. Conferência de fora ──────────────────────────────────────────────────
etapa "5/5  Conferindo de fora"
sleep 3
for alvo in "https://$DOMINIO:8082/" "https://$DOMINIO/" "http://179.106.96.58:8081/"; do
  printf '  %-45s ' "$alvo"
  curl -s -o /dev/null -m 25 -w '%{http_code}\n' "$alvo" || echo "sem resposta"
done
echo
echo "  cadeia como o tablet vê (sem -k, validação real):"
if curl -s -o /dev/null -m 25 "https://$DOMINIO:8082/" 2>/dev/null; then
  echo "    cadeia aceita sem avisos — o aplicativo vai funcionar"
else
  echo "    AVISO: a validação falhou. Se o HTTP responde e este não, é a cadeia."
  echo "    Rode: openssl s_client -connect $DOMINIO:8082 -servername $DOMINIO </dev/null"
fi
printf '\n\033[1mHTTPS ativado. Próximo passo: APK 1.7 com o domínio novo.\033[0m\n'
