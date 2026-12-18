# Políticas de prevenção a fraude (demonstração)

Documento fictício usado pelo agente via RAG. Cada seção é uma política citável.

## FP-001: Compra em país diferente com dispositivo novo
Transação de cartão não presente realizada em país diferente do país de origem do cliente, a partir de um dispositivo novo nunca visto, deve ser recusada quando o país não constar no histórico de viagem do cliente. É o padrão mais comum de conta tomada (account takeover).

## FP-002: Exceção de viagem conhecida
Compra em país diferente do país de origem pode ser aprovada mesmo com dispositivo novo quando o país consta no histórico de viagem recente do cliente e o valor não ultrapassa 3 vezes o ticket médio. Clientes em viagem trocam de celular e de chip com frequência.

## FP-003: Velocidade de transações
Cinco ou mais transações do mesmo cliente em dez minutos caracterizam teste de cartão ou ataque automatizado. Muitas transações em pouco tempo devem ser recusadas até contato com o cliente.

## FP-004: Conta nova com valor elevado
Conta nova, com menos de 30 dias, realizando compra com valor acima de 2 vezes o ticket médio deve ser recusada. Contas recém-abertas são usadas para lavagem e golpes de laranja.

## FP-005: Valor muito acima da média
Valor muito acima da média histórica do cliente, superior a 5 vezes o ticket médio, exige dispositivo conhecido e país de origem. Caso contrário, recusar.

## FP-006: Cliente desconhecido
Cliente desconhecido, sem cadastro ou sem histórico na base, não pode ter transação aprovada automaticamente. Recusar e direcionar para onboarding com KYC.

## FP-007: Alto valor
Transações de alto valor, a partir de 10 mil, só podem ser aprovadas em dispositivo conhecido e com autenticação forte do cliente.

## FP-008: Princípio da decisão explicável
Toda decisão deve citar a política aplicada. Sinais isolados sem padrão de fraude, com valor compatível com o perfil do cliente, devem ser aprovados para não gerar atrito. Dados pessoais não são enviados ao modelo: apenas identificadores (LGPD).
