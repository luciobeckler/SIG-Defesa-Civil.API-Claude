# SIG-Defesa Civil — contexto do projeto

Sistema de gestão de vistorias de risco da Defesa Civil de Sabará/MG (TCC, IFMG).
Substitui um processo manual em papel/planilha por um fluxo digital web/móvel
com funcionamento **offline-first** para vistorias em campo.

## Repositórios / estrutura

Dois repositórios, em pastas irmãs:

- **Backend (esta pasta):** `SIG-Defesa-Civil.API` — GitHub `luciobeckler/SIG-Defesa-Civil.API-Claude`.
  Contém também o deploy: `docker-compose.yml`, `Dockerfile`, `nginx.conf`.
- **Frontend:** `../sig-defesa-civil-frontend` — GitHub `luciobeckler/sig-defesa-civil-frontend`.

## Tecnologias

- **Backend:** ASP.NET Core 8 (.NET 8), EF Core + PostgreSQL (Npgsql).
- **Frontend:** Angular 20 + Ionic 8, componentes standalone, Signals.
- **Deploy:** Docker Compose (postgres 16 + api + nginx) em servidor on-premises da prefeitura.

## Como rodar localmente

```bash
# Backend → https://localhost:7180 (+ http://localhost:5218)
cd SIG-Defesa-Civil.API
dotnet run --launch-profile https

# Frontend → http://localhost:4200 (proxy.conf.json encaminha /api → https://localhost:7180)
cd ../sig-defesa-civil-frontend
npm start
```

- Connection string de dev e segredos ficam em **User Secrets** (`dotnet user-secrets`), não no repo.
  Banco local: `Host=localhost;Port=5432;Database=sig-defesa-civil;Username=postgres`.
- As migrations são **aplicadas automaticamente no startup** (`MigrateAsync` em `Infrastructure/Seeders/AdminSeeder.cs`), que também semeia o admin a partir de `AdminSeed__*`.

## Comandos de validação

- **Compilar backend sem travar no .exe** (quando a API está rodando): `dotnet build --nologo -v q -t:CoreCompile`.
- **Build do frontend:** `npx ng build --configuration development`.
- **Migrations:** a API trava a DLL — **pare a API antes**. Depois: `dotnet build`, `dotnet ef migrations add <Nome> --no-build`, `dotnet ef database update --no-build`.
  Atenção: `--no-build` usa a DLL já compilada; sempre `dotnet build` **após** criar a migration antes de aplicar.

## Convenções e decisões de modelo (importantes)

- **Campos de seleção da vistoria são TEXTO, não enums** (edificação, estrutura, grau, tipo de risco, áreas afetadas, motivação, orientações, interdição, remoção, caracterização). Isso permite **opções personalizadas do catálogo** (`OpcaoCampoVistoria` / `opcoes_campo_vistoria`), criadas em runtime pelos usuários. Enums antigos desses campos foram removidos; `GrauRisco`, `TipificacaoOcorrencia` e `Encaminhamento` permanecem (usados fora da vistoria).
- **Cidadãos NÃO são usuários.** A abertura é um endpoint público e o solicitante não tem conta.
  Os dados dele ficam em colunas `Solicitante*` da própria tabela `ocorrencias`, mapeadas como
  **owned entity** do EF (`SolicitanteOcorrencia`) — por isso o código lê `ocorrencia.Solicitante.Nome`
  mas **não** existe `Include(o => o.Solicitante)` (owned carrega junto; `Include` quebra).
  Como consequência, `ocorrencias.CriadoPorId`, `arquivos.enviado_por` e `log_acesso_lgpd.UsuarioId`
  são **nullable** (nulo = veio do portal público). Nunca recriar contas `CIDADAO`.
  Os dados são um retrato da abertura: editar uma ocorrência não altera as demais do mesmo CPF.
- **Tipificação é multivalorada nas duas etapas.** `AvaliacaoRisco.TipificacaoInicial` e
  `Vistoria.TipificacaoOcorrencia` são `List<string>` (`text[]`) — uma ocorrência costuma
  acumular mais de uma (trincas + infiltração). Texto, não enum, para aceitar as opções do catálogo.
- **Views de BI bloqueiam migrations.** O PostgreSQL recusa alterar o tipo de uma coluna lida por
  uma view. Por isso o `Program.cs` roda `ViewsBiSeeder.RemoverAsync` → migrations → `SeedAsync`.
  Migration aplicada à mão (`dotnet ef database update`) precisa derrubar as `vw_bi_*` ela mesma.
- **Protocolo** no formato `AAAA-NNNN` (ex.: `2026-0001`), gerado pela sequence `seq_protocolo_ano`.
- **Storage de arquivos:** uma pasta por categoria, espelhando a Central de Documentos — ver `Services/Storage/PastasArquivo.cs`. Vale para storage local e Cloudflare R2. Templates de relatório ficam em `/arquivos/templates` (fora do banco).
- **Notificados** = quem recebeu o relatório (propriedade da ocorrência, **não** uma etapa); podem ser registrados a qualquer momento e não alteram o status. Recebimento `EMAIL` ou `PRESENCIAL` (presencial exige assinatura do notificado).
- **Um único agendamento ATIVO por ocorrência.** `AgendarAsync` cancela os ATIVO anteriores ao
  criar o novo e **herda a equipe** do ciclo anterior. A equipe é obrigatória na etapa 4
  (`RegistrarVistoriaAsync` recusa sem `Vistoriador1Id`), e os dois lados resolvem o agendamento
  pelo **maior `Numero` entre os ATIVO** — a tela (`agendamentoAtivo`) e o serviço precisam
  concordar nisso. Quando havia vários ATIVO, a tela pegava o mais antigo (a listagem vem por
  `Numero` crescente) e liberava a etapa 4 com base numa equipe que o POST não usava: 422 em campo,
  engolido pelo app como "Salvo localmente". Correção dos registros antigos em
  `Scripts/Correcao/destravar_agendamentos_sem_equipe.sql`.
- **Offline-first:** vistorias podem ser preenchidas sem rede (fila local + fotos no Filesystem + sincronização idempotente ao reconectar). A assinatura do munícipe é **obrigatória** para registrar a vistoria.
- **A fila offline é só para falha de transporte.** Em `submitVistoria`, recusa do servidor
  (4xx, menos 408/429) sobe como `VistoriaRecusadaError` e aparece na tela com o rascunho
  intacto; sem rede, timeout e 5xx vão para a fila. Enfileirar uma recusa é perda de dados:
  o reenvio idêntico é recusado igual, esgota as tentativas e vira `ERROR` invisível.
  Coberto por `vistoria-offline.service.spec.ts` — não trocar por um `catch` genérico.
  `HttpErrorResponse` **não** estende `Error`: testar `instanceof Error` descarta a mensagem
  da API. A fila aparece na listagem sempre que tem item, não só em modo offline.
- Código, comentários e mensagens de commit em **português**.

## Segurança — invariantes

- **Controllers fechados por padrão.** `[Authorize]` na classe; `[AllowAnonymous]` só na abertura
  pública (`POST /ocorrencias`) e no acompanhamento (`GET /acompanhar`, `/acompanhar/relatorio`).
  Rota nova nasce fechada.
- **Identidade sempre do token** (`ObterUsuarioIdInterno()`), nunca de campo do corpo — inclusive no
  `revelar-dados`, cujo log de LGPD aponta quem acessou.
- **Rate limiting** (`Extensions/RateLimitingExtensions.cs`): `UseRateLimiter()` vem **depois** de
  `UseAuthentication()`, porque a cota é por usuário quando há login e por IP quando não há. A equipe
  registra ocorrências pela mesma rota pública que o cidadão; com cota só por IP, o balcão trava.
- **Upload público** passa pelo `Helper/ValidadorArquivoUpload.cs`: extensão permitida **e** *magic bytes*.
- **Anti-robô na abertura anônima** (`Services/Captcha/DesafioAntiRoboService.cs` + `GET /ocorrencias/desafio`;
  no app, `desafio-anti-robo.service.ts`): prova de trabalho SHA-256 (18 bits) + campo-isca `site`.
  Sem provedor externo — nada do cidadão sai do servidor (LGPD). Equipe logada não passa por ele.
  O SHA-256 do app é JavaScript puro de propósito: em HTTP o navegador desliga o `crypto.subtle`.
- **Perfis:** excluir/restaurar/exportar ocorrência e excluir agendamento, notificado e relatório
  exigem `ADMIN` ou `ATENDENTE` (são eles que operam, pelos dados de produção). Usuário desativado
  perde o acesso em até 60 s (`OnTokenValidated` com cache).
- **IP do cliente** confia no `X-Forwarded-For` só porque o nginx o sobrescreve com `$remote_addr`
  (`nginx-comum.conf`). Voltar a `$proxy_add_x_forwarded_for` torna o IP da auditoria forjável.
- **`.dockerignore`:** nunca `**/*.sql` — `Scripts/BI/views_bi.sql` é recurso embutido; sem ele as
  views de BI somem no startup sem erro visível.

## Operação no servidor

- **`~/app/www/app/` guarda os APKs** distribuídos aos tablets e **não vem no build**. Toda troca de
  `www` precisa levá-la junto.
- **Ambiente de treino** (`~/treino`, exposto por `treino.*` no nginx de produção) usa a **mesma imagem**
  `app-api:latest`. Depois de um deploy, atualizá-lo com
  `cd ~/treino && docker compose -p treino up -d --force-recreate --no-build api-treino` e
  `docker exec app-nginx-1 nginx -s reload` (o nginx guarda o IP antigo do contêiner).
- **APK:** assinar sempre com a chave de publicação oficial (`Documents\Chaves-SIG-Defesa-Civil`,
  mesma da 1.6/1.7). Outra chave não instala por cima e obriga a desinstalar — perdendo a fila offline.
  Com o projeto no OneDrive, as saídas do Gradle vão para `%LOCALAPPDATA%\sig-defesa-civil-android-build`.
- **`nginx-comum.conf` e `nginx.conf` são bind mount de arquivo**: depois de alterá-los, recriar o
  contêiner (`docker compose up -d --force-recreate nginx`) — reload não enxerga o arquivo novo.
- **Backup:** `Scripts/Deploy/servidor/backup.sh` (instalado em `~/ops`, cron diário) e
  `ensaiar_restauracao.sh`. Arquivos `auto-*` em `~/backups`; a retenção nunca toca os manuais.
- **HTTPS:** `Scripts/Deploy/emitir_certificado.sh` (DNS-01 via acme-dns) e `ativar_https.sh`
  (exige `--confirmo-producao`, não copia arquivos locais, não recria contêiner).

## Fluxo da ocorrência (status)

`ABERTA → EM_AVALIACAO → VISTORIA_SOLICITADA → VISTORIA_REALIZADA → NOTIFICADA → ENCERRADA` (+ `CANCELADA`).
Etapas: 1) abertura, 2) avaliação de risco, 3) agendamento (calendário/agenda, equipe de **até 4** vistoriadores; só o 1º é obrigatório), 4) vistoria presencial (offline, assinatura obrigatória), relatório (gerado a partir de template + retorno do relatório **assinado em PDF**), notificados (propriedade), 6) encaminhamento final. A entrega do relatório é **sempre por e-mail** (não há canal configurável).

## Deploy de produção

Produção roda a `master` desde out/2026, com dados reais — **nunca `docker compose down -v`**.
Roteiro de cada deploy: backup conferido (`~/ops/backup.sh --completo`), commit anotado para
rollback, `git pull --ff-only`, `docker compose build -q api` **antes** de
`up -d --no-build api`; front buildado da `master` limpa, enviado para `www.novo`, com
`www/app` copiada antes da troca por `mv`. Migration que muda tipo de coluna precisa de `USING`
para preservar dados — teste contra uma cópia do backup. Depois, atualizar o treino.
O `HANDOFF.md` é um diário de sessões até 09/10/2026, mantido só como histórico.
