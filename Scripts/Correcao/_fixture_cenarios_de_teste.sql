-- Reproduz os quatro cenários encontrados em produção, para validar
-- destravar_agendamentos_sem_equipe.sql contra o schema real.
BEGIN;

INSERT INTO usuarios ("Id","Nome","Email","TipoUsuario","Ativo","CriadoEm") VALUES
  (1,'Agente Um','um@x.test','VISTORIADOR',true,now()),
  (2,'Agente Dois','dois@x.test','VISTORIADOR',true,now()),
  (3,'Coordenacao','coord@x.test','ADMIN',true,now());

INSERT INTO ocorrencias ("Id","Protocolo","DescricaoProblema","Status","AbertaEm","AtualizadoEm") VALUES
  (10,'2026-0010','armadilha: 2 ATIVO, equipe so no antigo','VISTORIA_SOLICITADA',now(),now()),
  (20,'2026-0020','nunca teve equipe em ciclo nenhum',        'VISTORIA_SOLICITADA',now(),now()),
  (30,'2026-0030','ja funciona: ATIVO unico com equipe',      'VISTORIA_SOLICITADA',now(),now()),
  (40,'2026-0040','2 ATIVO, equipe no mais novo',             'VISTORIA_SOLICITADA',now(),now()),
  (50,'2026-0050','outro status: o script NAO pode tocar',    'VISTORIA_REALIZADA', now(),now());

INSERT INTO agendamentos_vistoria
  ("Id","OcorrenciaId","Numero","Status","AgendadoPorId","AgendadoEm","Vistoriador1Id","Vistoriador2Id") VALUES
  -- 10: o frontend antigo via o nº1 (com equipe), a API usa o nº3 (sem) -> 422
  (101,10,1,'ATIVO'    ,3,now(),1   ,2),
  (102,10,2,'CANCELADO',3,now(),NULL,NULL),
  (103,10,3,'ATIVO'    ,3,now(),NULL,NULL),
  -- 20: nenhum ciclo com equipe -> precisa de escolha humana
  (201,20,1,'ATIVO'    ,3,now(),NULL,NULL),
  -- 30: caso saudável, não deve mudar
  (301,30,1,'ATIVO'    ,3,now(),2   ,NULL),
  -- 40: dois ATIVO, equipe já está no vigente -> só cancela o antigo
  (401,40,1,'ATIVO'    ,3,now(),NULL,NULL),
  (402,40,2,'ATIVO'    ,3,now(),1   ,NULL),
  -- 50: ocorrência em outro status, com ATIVO sem equipe. Serve de controle:
  -- o passo 2 do script é global por desenho (um único ATIVO é invariante de
  -- toda ocorrência), mas o passo 3 não deve herdar nada aqui.
  (501,50,1,'ATIVO'    ,3,now(),NULL,NULL);

COMMIT;
