-- 60 clientes fictícios: c-001..c-060 (BR). Um terço tem histórico de viagem para PT e US.
insert into fraud.customer_profile (customer_id, home_country, avg_ticket, account_age_days, known_devices, travel_countries)
select format('c-%s', lpad(i::text, 3, '0')),
       'BR',
       200 + (i * 7) % 300,
       400,
       array[format('dev-c-%s-a', lpad(i::text, 3, '0'))],
       case when i % 3 = 0 then array['PT', 'US'] else '{}'::text[] end
from generate_series(1, 60) as i;

-- cliente usado no cenário de velocidade
insert into fraud.customer_profile values ('c-099', 'BR', 300, 900, array['dev-c-099-a'], '{}');
