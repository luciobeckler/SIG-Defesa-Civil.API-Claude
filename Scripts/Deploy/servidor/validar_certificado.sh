#!/usr/bin/env bash
#
# Decide se um par fullchain/chave pode chegar ao nginx.
#
#   validar_certificado.sh <fullchain.pem> <privkey.pem> [--homologacao]
#
# Roda NO SERVIDOR (instalado em ~/acme pelo emitir_certificado.sh). É chamado
# na emissão, na ativação e em toda renovação: nenhum certificado entra no
# nginx sem passar por aqui.
#
# Reprova (código de saída 1) quando:
#   1. a chave privada não corresponde ao certificado;
#   2. o certificado não cobre o domínio;
#   3. está vencido;
#   4. o arquivo não traz a cadeia — só o certificado do domínio faz o
#      navegador funcionar e o aplicativo dos tablets falhar, porque o Android
#      valida a cadeia inteira;
#   5. a cadeia não fecha usando APENAS as raízes ISRG X1/X2. É a simulação do
#      tablet com Android 7.0, que não tem essas raízes no sistema e confia
#      só no que o APK embute (res/raw/isrg_root_x1.pem e x2). Passar aqui
#      significa que o tablet mais antigo aceita o certificado.
#
# --homologacao pula o item 5: certificados do ambiente de testes do
# Let's Encrypt encadeiam em raízes falsas de propósito ("Pretend Pear X1").
set -euo pipefail

CERT="${1:-}"
CHAVE="${2:-}"
MODO="${3:-}"
DOMINIO="defesacivil.sabara.mg.gov.br"
RAIZ_X1="/etc/ssl/certs/ISRG_Root_X1.pem"
RAIZ_X2="/etc/ssl/certs/ISRG_Root_X2.pem"

reprovar() { echo "  REPROVADO: $*" >&2; exit 1; }
ok() { echo "  ok  $*"; }

[ -n "$CERT" ] && [ -n "$CHAVE" ] || { awk 'NR>1 && /^#/ {sub(/^# ?/, ""); print; next} NR>1 {exit}' "$0"; exit 2; }
[ -s "$CERT" ]  || reprovar "certificado ausente ou vazio: $CERT"
[ -s "$CHAVE" ] || reprovar "chave ausente ou vazia: $CHAVE"

# 1. Par — compara as chaves públicas, o que funciona tanto para RSA quanto EC.
pub_cert=$(openssl x509 -in "$CERT" -noout -pubkey | openssl sha256)
pub_chave=$(openssl pkey -in "$CHAVE" -pubout | openssl sha256)
[ "$pub_cert" = "$pub_chave" ] || reprovar "a chave privada não corresponde ao certificado"
ok "chave corresponde ao certificado ($(openssl pkey -in "$CHAVE" -noout -text | head -1 | tr -d '()'))"

# 2. Nome
openssl x509 -in "$CERT" -noout -checkhost "$DOMINIO" | grep -q "does match" \
  || reprovar "o certificado não cobre $DOMINIO"
ok "cobre $DOMINIO"

# 3. Validade
venc=$(openssl x509 -in "$CERT" -noout -enddate | cut -d= -f2)
openssl x509 -in "$CERT" -noout -checkend 0 >/dev/null || reprovar "vencido em $venc"
ok "válido até $venc"
openssl x509 -in "$CERT" -noout -checkend $((30*86400)) >/dev/null \
  || echo "  AVISO: vence em menos de 30 dias"

# 4. Cadeia presente
qtd=$(grep -c "BEGIN CERTIFICATE" "$CERT" || true)
[ "$qtd" -ge 2 ] || reprovar "só $qtd certificado no arquivo — falta a cadeia intermediária (use o fullchain)"
ok "cadeia com $qtd certificados"

# 5. Simulação do Android 7.0 — só as raízes que o APK embute.
if [ "$MODO" = "--homologacao" ]; then
  echo "  --  cadeia contra ISRG X1/X2: pulada (certificado de homologação)"
else
  tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
  # Primeiro bloco = certificado do domínio; o resto = intermediários.
  awk -v d="$tmp" '/BEGIN CERTIFICATE/{n++} {print > (d "/c" n ".pem")}' "$CERT"
  cat "$tmp"/c[2-9]*.pem > "$tmp/intermediarios.pem"
  cat "$RAIZ_X1" "$RAIZ_X2" > "$tmp/raizes_do_apk.pem"
  # -no-CApath/-no-CAstore: ignora o repositório do sistema; só valem as raízes do APK.
  if openssl verify -no-CApath -no-CAstore -CAfile "$tmp/raizes_do_apk.pem" \
       -untrusted "$tmp/intermediarios.pem" -purpose sslserver \
       -verify_hostname "$DOMINIO" "$tmp/c1.pem" >/dev/null 2>"$tmp/erro"; then
    ok "cadeia fecha só com as raízes do APK — tablet com Android 7.0 aceita"
  else
    motivo=$(grep -m1 -oE "error [0-9]+ at [0-9]+ depth lookup: .*" "$tmp/erro" || tail -1 "$tmp/erro")
    reprovar "a cadeia NÃO fecha com ISRG X1/X2 (${motivo#*lookup: }). Um tablet com Android 7.0 recusaria a conexão."
  fi
fi

echo "  APROVADO"
