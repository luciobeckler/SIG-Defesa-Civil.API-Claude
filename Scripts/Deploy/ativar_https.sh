#!/usr/bin/env bash
#
# Liga o HTTPS em produção com o certificado do emitir_certificado.sh.
#
#   bash Scripts/Deploy/ativar_https.sh --confirmo-producao
#
# ⚠ MUDA O QUE ESTÁ NO AR. Só com aprovação explícita do usuário para ESTA etapa.
#
# Pré-requisito: emitir_certificado.sh concluído sem --homologacao (par real e
# aprovado em ~/acme/saida no servidor).
#
# Diferenças em relação à versão anterior deste script, e o porquê:
#
#  • Não copia nada da máquina local para ~/app. A versão anterior enviava
#    nginx.conf, nginx-comum.conf e docker-compose.yml da árvore de trabalho —
#    e com isso publicaria junto qualquer alteração ainda não aprovada (em
#    03/12/2026, o lote de segurança inteiro do nginx). O bloco TLS sai do
#    nginx-tls-modelo.conf do checkout do PRÓPRIO servidor.
#
#  • Não recria o contêiner do nginx. As pastas nginx-tls/ e certs/ já estão
#    montadas nele, e arquivo novo numa pasta montada aparece sozinho. O teste
#    (nginx -t) roda no contêiner que está no ar e só um reload aplica: a porta
#    80 não cai em momento nenhum, nem se a configuração reprovar. A versão
#    anterior recriava ANTES de testar — configuração ruim derrubava tudo até
#    o rollback.
#
# Rollback manual, se preciso depois:
#   ssh … 'rm ~/app/nginx-tls/tls.conf && docker exec app-nginx-1 nginx -t && docker exec app-nginx-1 nginx -s reload'
set -euo pipefail

DOMINIO="defesacivil.sabara.mg.gov.br"
HOST="luciobeckler@192.168.8.15"
CHAVE_SSH="$HOME/.ssh/id_ed25519_sig"
CERTS="/var/sig-defesa-civil/certs"
NGINX="app-nginx-1"

if [ "${1:-}" != "--confirmo-producao" ]; then
  awk 'NR>1 && /^#/ {sub(/^# ?/, ""); print; next} NR>1 {exit}' "${BASH_SOURCE[0]}"
  exit 2
fi

sr() { ssh -i "$CHAVE_SSH" -o ConnectTimeout=15 -o BatchMode=yes "$HOST" "$@"; }
etapa() { printf '\n\033[1m── %s\033[0m\n' "$1"; }

# ── 1. Pré-condições — qualquer falha aqui para sem tocar em nada ────────────
etapa "1/6  Pré-condições"
sr "set -e
  [ -s ~/acme/saida/fullchain.pem ] || { echo '  ERRO: não há certificado real em ~/acme/saida. Rode emitir_certificado.sh antes.'; exit 1; }
  ~/acme/validar_certificado.sh ~/acme/saida/fullchain.pem ~/acme/saida/privkey.pem
  [ -f ~/app/nginx-tls-modelo.conf ] || { echo '  ERRO: ~/app/nginx-tls-modelo.conf não existe no servidor.'; exit 1; }
  montagens=\$(docker inspect $NGINX --format '{{range .Mounts}}{{.Destination}} {{end}}')
  for m in /etc/nginx/tls /etc/nginx/certs; do
    echo \"\$montagens\" | grep -qw \"\$m\" || { echo \"  ERRO: \$m não está montado no $NGINX — este script não recria contêiner.\"; exit 1; }
  done
  echo '  ok  pastas de TLS e certificados montadas no contêiner no ar'
  docker exec $NGINX nginx -t 2>&1 | grep -q successful || { echo '  ERRO: o nginx JÁ reprova a configuração atual, antes de qualquer mudança. Investigar antes.'; exit 1; }
  echo '  ok  configuração atual do nginx aprovada (ponto de partida limpo)'"

# ── 2. Certificado no lugar ─────────────────────────────────────────────────
etapa "2/6  Instalando o certificado em $CERTS"
# O diretório é de root; o contêiner escreve por ele. O par anterior (se houver)
# vira .anterior. Isto sozinho não muda nada no ar: nenhum bloco aponta para
# esses arquivos até a etapa 3.
sr "docker run --rm --user 0 --entrypoint sh -v ~/acme/saida:/origem:ro -v $CERTS:/destino \"\$(cat ~/acme/imagem.txt)\" -c '
    set -e
    [ -f /destino/fullchain.pem ] && cp -p /destino/fullchain.pem /destino/fullchain.pem.anterior
    [ -f /destino/privkey.pem ]   && cp -p /destino/privkey.pem   /destino/privkey.pem.anterior
    cp /origem/fullchain.pem /destino/fullchain.pem
    cp /origem/privkey.pem   /destino/privkey.pem
    chmod 644 /destino/fullchain.pem; chmod 600 /destino/privkey.pem
    ls -l /destino | sed \"s/^/      /\"'"

# ── 3 e 4. Bloco TLS + teste no contêiner no ar ─────────────────────────────
etapa "3/6  Ativando o bloco HTTPS (do checkout do servidor)"
sr "cp ~/app/nginx-tls-modelo.conf ~/app/nginx-tls/tls.conf && echo '  ok  nginx-tls/tls.conf criado'"

etapa "4/6  nginx -t no contêiner no ar"
if sr "docker exec $NGINX nginx -t" 2>&1 | grep -q successful; then
  echo "  ok  aprovado — recarregando (sem queda)"
  sr "docker exec $NGINX nginx -s reload"
else
  echo "  REPROVADO — desfazendo. A configuração nunca foi carregada: a porta 80 não caiu."
  sr "docker exec $NGINX nginx -t" 2>&1 | tail -4 | sed 's/^/      /'
  sr "rm -f ~/app/nginx-tls/tls.conf && docker exec $NGINX nginx -t 2>&1 | tail -1"
  exit 1
fi

# ── 5. Conferência ──────────────────────────────────────────────────────────
etapa "5/6  Conferindo"
sleep 2
echo "  cadeia SERVIDA pelo nginx, contra só as raízes do APK (Android 7.0):"
sr "set -e; t=\$(mktemp -d); trap 'rm -rf \$t' EXIT
  openssl s_client -connect 127.0.0.1:443 -servername $DOMINIO -showcerts </dev/null 2>/dev/null \
    | awk '/BEGIN CERT/,/END CERT/' > \$t/servida.pem
  awk -v d=\$t '/BEGIN CERTIFICATE/{n++} {print > (d \"/c\" n \".pem\")}' \$t/servida.pem
  cat \$t/c[2-9]*.pem > \$t/inter.pem
  cat /etc/ssl/certs/ISRG_Root_X1.pem /etc/ssl/certs/ISRG_Root_X2.pem > \$t/raizes.pem
  openssl verify -no-CApath -no-CAstore -CAfile \$t/raizes.pem -untrusted \$t/inter.pem \
    -purpose sslserver -verify_hostname $DOMINIO \$t/c1.pem >/dev/null \
    && echo '    ok  tablet com Android 7.0 aceita' \
    || { echo '    FALHOU — o nginx serve uma cadeia que o Android 7.0 recusa. Considere desfazer.'; exit 1; }"

for alvo in "https://$DOMINIO:8082/" "http://179.106.96.58:8081/" "http://192.168.8.15/"; do
  printf '  %-44s ' "$alvo"
  curl -s -o /dev/null -m 25 -w '%{http_code}\n' "$alvo" || echo "sem resposta"
done
echo "  (https sem -k: a validação da cadeia é real. 8081 e IP interno seguem em HTTP de propósito — os tablets dependem deles.)"

# ── 6. Renovação automática ────────────────────────────────────────────────
etapa "6/6  Ligando a renovação diária"
sr "set -e
  ( crontab -l 2>/dev/null | grep -v '# sig-renovar-certificado'
    echo '17 3 * * * \$HOME/acme/renovar_certificado.sh >/dev/null 2>&1 # sig-renovar-certificado' ) | crontab -
  crontab -l | grep sig-renovar-certificado | sed 's/^/      /'
  ~/acme/renovar_certificado.sh && echo \"  ok  primeira execução limpa; validade: \$(cat ~/acme/dias_restantes) dias\""

printf '\n\033[1mHTTPS ligado em https://%s:8082\033[0m\n' "$DOMINIO"
echo "Sem redirecionamento de HTTP e sem HSTS, de propósito: os tablets seguem em HTTP"
echo "até o APK com as raízes embutidas estar em todos. Ver S-05 no plano de segurança."
