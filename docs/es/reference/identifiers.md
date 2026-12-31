<a name="top"></a>

[English](../../reference/identifiers.md#top) · [Русский](../../ru/reference/identifiers.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/reference/identifiers)**

← Anterior: [Valores integrados](./builtins.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Códigos de error](./errors.md#top) →

---

# El catálogo de identificadores

**Úselo cuando** necesite un identificador técnico que tenga que _verse_ real y **pasar
una revisión de formato**: un UUID, un correo electrónico, un IBAN, un número de tarjeta
de pago, un número fiscal o de documento con suma de verificación, sin inventarlo a mano
ni copiar uno verdadero. Cada ruta de esta página es un valor para
[`type="template"`](../generators/template.md#top); el atributo
[`value`](./attributes.md#top) es una **ruta con puntos** que elige cuál identificador.

Esta página reúne los identificadores que más se piden. En los paquetes de país hay muchos
más —`mexico.docs.curp`, `united_kingdom.docs.nhs`, `germany.finance.iban`— y el
[catálogo](../data-packs/catalogue.md#top) muestra todas las direcciones de todos los paquetes.
Para el recorrido guiado del mismo generador —datos de personas, fechas, localización— vea
el [generador `template`](../generators/template.md#top).

> [!NOTE]
> **Las salidas son ilustrativas**
>
> Cada valor de abajo viene de un [`seed`](../core-concepts/determinism.md#top) fijo, así que
> es reproducible, pero la cadena exacta puede diferir entre versiones del núcleo. Léalos
> como ejemplos de _forma_, no como garantías.

## Cómo llamarlos

Dos reglas de nombrado parten el catálogo en dos:

- Los identificadores **globales** llevan el prefijo `common.` — `common.id.uuid`,
  `common.finance.iban`, `common.payment.card.pan`, `common.phone.e164`.
- Los **específicos de un país** empiezan con el nombre del país — `usa.docs.ssn`,
  `usa.tax.ein`, `brazil.tax.cpf`, `poland.docs.pesel`.

```xml
<gen type="template" value="common.id.uuid"/>
<gen type="template" value="usa.docs.ssn"/>
```

Las rutas de `common` y `usa` funcionan nada más instalar. Para cualquier otro país,
instale antes su paquete: `tdcv2 pack add brazil`
([Instalar paquetes](../data-packs/installing-packs.md#top)).

Una ruta desconocida es un error duro, nunca un vacío silencioso:

`tdcv2 bad.tdc`

```
error[TDC071]: unknown template path "usa.docs.nope"
 --> bad.tdc:2:48
  |
2 | <gen type="template" value="usa.docs.nope"/>
  |                             ^^^^^^^^^^^^^
```

## Por qué estos pasan la validación

La mayoría de los identificadores «de aspecto numérico» llevan un **dígito de control**
calculado a partir del resto del número (Luhn, mod-11, ISO 7064, GS1 mod-10, …). Diez
dígitos al azar reprueban la primerísima revisión de formato, así que una prueba armada
sobre ellos no sirve de nada. Estas plantillas lo calculan, así que el valor
**pasa su suma de verificación**. Cómo se define cada dígito de control se explica
[más abajo](#cómo-se-construyen-los-dígitos-de-control).

> [!CAUTION]
> **Un número válido puede ser el de alguien**
>
> El resto del número se sortea al azar. Un SSN, un CPF, un PESEL, un número fiscal, un IBAN o
> un teléfono hecho así está bien formado, y **puede pertenecer a una persona o empresa
> real**. No llame ni escriba a los teléfonos generados, no envíe dinero a las cuentas
> generadas y no presente los identificadores generados a un servicio real.

### Rutas que nunca dan un número real

Solo estas rutas sortean dentro de un rango apartado para ejemplos, ficción o pruebas:

| Ruta | Rango | Quién lo apartó |
| :--- | :---- | :-------------- |
| `common.internet.email`, `common.internet.domain`, `common.internet.url` | Dominios bajo `.test`, `.example` y `.invalid` | [RFC 2606](https://www.rfc-editor.org/rfc/rfc2606) |
| `common.internet.ipv4` | Redes privadas: 10/8, 172.16/12, 192.168/16 | [RFC 1918](https://www.rfc-editor.org/rfc/rfc1918) |
| `common.internet.ipv6` | `2001:db8::/32`, para documentación | [RFC 3849](https://www.rfc-editor.org/rfc/rfc3849) |
| `usa.phone`, `canada.phone` | De `555-0100` a `555-0199` tras un código de área real | [NANPA](https://nanpa.com/numbering/555-line-numbers) |
| `united_kingdom.phone` | De `07700 900000` a `07700 900999`, para ficción de radio y televisión | Ofcom, según el [GOV.UK Design System](https://design-system.service.gov.uk/patterns/phone-numbers/) |
| `france.phone` | De `06 39 98 00 00` a `06 39 98 99 99`, para películas y otra ficción | [Arcep](https://www.arcep.fr/uploads/tx_gsavis/18-0881.pdf) |
| `germany.phone` | Cinco bloques fijos (Berlín, Fráncfort, Hamburgo, Colonia, Múnich) y dos móviles, para películas | [Bundesnetzagentur](https://www.bundesnetzagentur.de/DE/Fachthemen/Telekommunikation/Nummerierung/DramaNumbers/artikel.html) |
| `ireland.phone` | De `089 011 0000` a `089 011 0999`, para ficción | [ComReg](https://www.comreg.ie/media/2021/07/ComReg-15136R3.pdf) |
| `united_kingdom.docs.nino` | Prefijo `QQ`, que no se emite | [HMRC](https://www.gov.uk/hmrc-internal-manuals/national-insurance-manual/nim39110) |
| `norway.docs.testFodselsnummer` | 80 sumado al mes, la forma de los números sintéticos de prueba de la propia Noruega | [Norsk helsenett](https://utviklerportal.nhn.no/en/information-services/persontjenesten/test-and-test-environment) |

Un parámetro que usted fija sustituye la parte reservada: `common.internet.email` con
`domain="gmail.com"` da direcciones que pueden ser de alguien.

Trate cualquier otra ruta como una fuente de números que pueden ser reales. Si el sistema que
prueba busca el número o actúa con él, use los valores de prueba que publica su responsable,
como las [tarjetas de prueba de Stripe](https://docs.stripe.com/testing).

## Parámetros

Muchos identificadores aceptan **parámetros**: se pasan como atributos comunes y
corrientes en [`<gen>`](./tags.md#top). Cualquier parámetro que omita se extrae al azar; el
que fije queda **clavado** en todas las filas, y el dígito de control siempre se vuelve a
calcular para seguir siendo válido.

El nombre de un parámetro nunca puede ser uno que el motor lea del propio `<gen>`:
`local`, `order`, `case`, `mask` y las demás envolturas. Un paquete que declare uno se
rechaza al cargarse, porque el parámetro parecería real y no se podría fijar. Por eso la
parte local del generador de correo es `user=` y no `local=`: `local=` fija el locale.

Un valor clavado tiene que tener el **mismo ancho** que la parte propia del identificador.
Son diseños fijos —el dígito de control se calcula sobre todo el valor—, así que una parte
más ancha o más estrecha no desplaza el diseño: lo rompe. `usa.finance.aba_routing` toma un
`prefix=` de dos caracteres y un `tail=` de seis; `prefix="12345"` o `tail="678"` es
`TDC276`, antes de la primera fila.

Por ejemplo, clave la parte de área de todos los números de seguro social de EE. UU.:

```xml
<gen type="template" value="usa.docs.ssn" area="555"/>
```

`tdcv2 ssn.tdc`

```
555772009
555599501
555844442
555579578
555258469
```

Todos los valores empiezan con `555`, y cada uno sigue siendo un SSN bien formado. **Use
un parámetro cuando** parte del identificador deba ser constante —un emisor fijo, una
oficina fiscal fija, un dominio fijo— mientras el resto varía.

### Cómo descubrir los parámetros de una ruta

Un parámetro no es más que una
[`<sequence name="…">`](../core-concepts/sequences.md#top) local dentro del
[paquete de datos](../data-packs/overview.md#top) que hay detrás de la ruta, y quien la
llama la anula con una constante. Así que los parámetros que acepta una ruta son
exactamente los nombres de las secuencias locales de su paquete. Uno equivocado es un
error claro (`TDC072`), nunca algo que se ignore en silencio:

`tdcv2 bad-param.tdc`

```
error[TDC072]: "bogus" is not a parameter of "usa.docs.ssn" — it would be ignored
 --> bad-param.tdc:2:47
  |
2 | <gen type="template" value="usa.docs.ssn" bogus="1"/>
  |                                           ^^^^^
```

Unas cuantas rutas representativas y los parámetros que exponen:

| Ruta                      | Parámetros                 |
| :------------------------ | :------------------------- |
| `common.internet.email`   | `user`, `domain`          |
| `common.internet.url`     | `scheme`, `domain`, `slug` |
| `common.internet.domain`  | `word`, `token`, `suffix`  |
| `common.finance.iban`     | `bban`                     |
| `common.payment.card.pan` | `base`                     |
| `usa.docs.ssn`            | `area`, `group`, `serial`  |
| `usa.tax.ein`             | `prefix`, `serial`         |
| `usa.tax.itin`            | `mid`, `group`, `serial`   |
| `usa.finance.aba_routing` | `prefix`, `tail`           |
| `usa.phone`               | `area`, `line`             |
| `germany.docs.lanr`       | `doctor`, `specialty`      |

> [!NOTE]
> **Solo dígitos**
>
> Los números de EE. UU. salen como dígitos sin más: `usa.docs.ssn` da `691768257`. Para
> imprimir separadores, añada una [máscara](../guides/masks-and-case.md#top):
> `mask="xxx-xx-xxxx"` da `691-76-8257`.

## Identificadores e internet

Identificadores opacos (UUID, ULID, Nano ID, ObjectId), hashes de commit y valores web
seguros. **Úselos cuando** un registro necesite una clave primaria, un correo falso o una
URL de relleno que jamás pueda chocar con una real.

```xml
<gen type="template" value="common.id.uuid"/>
<gen type="template" value="common.id.ulid"/>
<gen type="template" value="common.id.nanoid"/>
<gen type="template" value="common.git.sha"/>
```

`tdcv2 ids.tdc`

```
common.id.uuid        63af26a7-9997-4aa8-8883-bec8f2a5c541
common.id.ulid        5GQ9BM9G731XA1KW1KMYM9EGAK
common.id.nanoid      LKCYPokQsGREjVYrZvJjz
common.id.object_id   3ed9c528008a4cc46dbb53b2
common.git.sha        efffc5bd4c321932277f4ff77cc01993344ecd2e
common.system.semver  8.13.7
```

Los correos y los dominios usan dominios de primer nivel reservados por la IANA
(`.test`, `.invalid`, `.example`) y las IP caen en rangos privados o de documentación,
así que ninguno llega a un buzón, un sitio o un equipo real. La dirección MAC y el nombre de
usuario son valores al azar sin más:

`tdcv2 internet.tdc`

```
common.internet.email     qjoasyc4yx@sandbox-8s2332.test
common.internet.domain    test-26vh9o.test
common.internet.url       https://fixture-vaqpcg.example/atlas-sandbox-sandbox
common.internet.ipv4      10.251.85.160
common.internet.ipv6      2001:db8:c43:28eb:f2c:ee5:e:8d5
common.internet.mac       c5:62:b8:e2:af:d3
common.internet.username  lfmln1e_b
```

| Ruta                       | Produce                                                                     | Ejemplo                                                |
| :------------------------- | :-------------------------------------------------------------------------- | :----------------------------------------------------- |
| `common.git.sha`           | SHA-1 de commit de Git (40 caracteres hex en minúsculas)                    | `efffc5bd4c321932277f4ff77cc01993344ecd2e`             |
| `common.id.nanoid`         | Nano ID (21 caracteres, alfabeto seguro para URL `A–Za–z0–9_-`)             | `LKCYPokQsGREjVYrZvJjz`                                |
| `common.id.object_id`      | ObjectId de MongoDB (24 caracteres hex en minúsculas)                       | `3ed9c528008a4cc46dbb53b2`                             |
| `common.id.ulid`           | ULID (26 caracteres, base32 de Crockford; primer carácter 0–7)              | `5GQ9BM9G731XA1KW1KMYM9EGAK`                           |
| `common.id.uuid`           | UUID v4 (RFC 4122 — versión 4, variante 8/9/a/b)                            | `63af26a7-9997-4aa8-8883-bec8f2a5c541`                 |
| `common.internet.domain`   | Dominio falso seguro — token.suffix (TLD reservados por RFC 2606)           | `test-26vh9o.test`                                     |
| `common.internet.email`    | Correo seguro — parte local de 10 caracteres @ dominio falso seguro         | `qjoasyc4yx@sandbox-8s2332.test`                       |
| `common.internet.ipv4`     | IPv4 en rangos privados (10/8, 172.16/12, 192.168/16)                       | `10.251.85.160`                                        |
| `common.internet.ipv6`     | IPv6 en el rango de documentación 2001:db8::/32                             | `2001:db8:c43:28eb:f2c:ee5:e:8d5`                      |
| `common.internet.mac`      | Dirección MAC — seis octetos hex en minúsculas separados por dos puntos     | `c5:62:b8:e2:af:d3`                                    |
| `common.internet.slug`     | Slug de URL — de 2 a 4 palabras en minúsculas unidas por guiones            | `test-atlas-sandbox`                                   |
| `common.internet.url`      | URL segura — scheme://safe-domain/slug (el esquema por omisión es https)    | `https://fixture-vaqpcg.example/atlas-sandbox-sandbox` |
| `common.internet.username` | Nombre de usuario — letra inicial y luego de 7 a 13 caracteres de `a–z0–9_` | `lfmln1e_b`                                            |
| `common.system.semver`     | Versión semántica — mayor 0–9, menor 0–19, parche 0–99                      | `8.13.7`                                               |

## Finanzas y pagos

IBAN, códigos SWIFT/BIC, PAN de tarjetas de pago y el número de ruta ABA de EE. UU.,
cada uno con una verificación real incorporada. **Úselos cuando** un fixture tenga que
sobrevivir a un validador de formato bancario o de Luhn.

```xml
<gen type="template" value="common.finance.iban"/>
<gen type="template" value="common.finance.bic"/>
<gen type="template" value="common.payment.card.pan"/>
<gen type="template" value="usa.finance.aba_routing"/>
```

`tdcv2 finance.tdc`

```
common.finance.iban       DE60077427668812994595
common.finance.bic        VROLFR00F1Y
common.payment.card.pan   4111111726740445
usa.finance.aba_routing   649946910
```

El IBAN lleva una verificación ISO 7064 mod-97 válida, el PAN una verificación Luhn válida y
el número de ruta una verificación mod-10 `[3,7,1]` válida. El PAN empieza por `411111` o
`424242`, pero el prefijo solo no lo convierte en una tarjeta de prueba. El IBAN es siempre alemán; los paquetes de país traen el suyo, como
`france.finance.iban`.

| Ruta                      | Produce                                                                       | Ejemplo                  |
| :------------------------ | :---------------------------------------------------------------------------- | :----------------------- |
| `common.finance.bic`      | SWIFT/BIC-11 (4 letras + país + 2 de localidad + 3 de sucursal)               | `VROLFR00F1Y`            |
| `common.finance.iban`     | IBAN (siempre DE, BBAN de 18 dígitos, verificación ISO 7064 mod-97)  | `DE60077427668812994595` |
| `common.payment.card.pan` | PAN de tarjeta de pago (prefijo `411111` o `424242`, 16 dígitos + verificación Luhn) | `4111111726740445`       |
| `usa.finance.aba_routing` | Número de ruta ABA de EE. UU. (8 dígitos + verificación mod-10 `[3,7,1]`)     | `649946910`              |

## Productos y dispositivos

Códigos de barras e identificadores de comercio y hardware: ISBN, EAN, UPC, GTIN, IMEI,
ICCID, ISSN. **Úselos cuando** un fixture de catálogo o de inventario tenga que
escanearse y validarse sin problemas.

```xml
<gen type="template" value="common.book.isbn13"/>
<gen type="template" value="common.product.ean13"/>
<gen type="template" value="common.device.imei"/>
```

`tdcv2 products.tdc`

```
common.book.isbn13     9783635567452
common.product.ean13   9418766812071
common.product.upc_a   277703531852
common.product.gtin14  69243931643417
common.device.imei     263236381039942
common.device.iccid    8910106572426433879
common.periodical.issn 23614552
common.vehicle.vin     XJV8TB3B7W5726830
```

| Ruta                     | Produce                                                                | Ejemplo               |
| :----------------------- | :--------------------------------------------------------------------- | :-------------------- |
| `common.book.isbn10`     | ISBN-10 (9 dígitos + verificación mod-11, 10 → X)                      | `1684319684`          |
| `common.book.isbn13`     | ISBN-13 (prefijo 978/979 + 9 dígitos + verificación GS1 mod-10)        | `9783635567452`       |
| `common.periodical.issn` | ISSN (base de 7 dígitos + verificación mod-11, pesos 8..2, 10 → X)     | `23614552`            |
| `common.product.ean13`   | EAN-13 (base de 12 dígitos + verificación GS1 mod-10)                  | `9418766812071`       |
| `common.product.gtin14`  | GTIN-14 (base de 13 dígitos + verificación GS1 mod-10)                 | `69243931643417`      |
| `common.product.upc_a`   | UPC-A (base de 11 dígitos + verificación GS1 mod-10)                   | `277703531852`        |
| `common.device.iccid`    | ICCID (89 + país + prefijo del emisor, 19 dígitos + verificación Luhn) | `8910106572426433879` |
| `common.device.imei`     | IMEI (base de 14 dígitos + dígito de control Luhn = 15 dígitos)        | `263236381039942`     |

## Seguridad y hashes

Llaves de API, códigos de un solo uso, secretos TOTP, JWT y digests crudos. **Úselos
cuando** necesite un relleno con forma de credencial para un flujo de autenticación o una
línea de log; nunca un secreto real.

```xml
<gen type="template" value="common.security.api_key"/>
<gen type="template" value="common.security.otp"/>
<gen type="template" value="common.security.sha256"/>
```

`tdcv2 security.tdc`

```
common.security.api_key      tdc_cxmmn0eD60xEB5CLOilveNjDyxBcYaaM
common.security.otp          874846
common.security.md5          db3d24933e41cbafde844af6dddc769f
common.security.sha1         313f20b6a4fb5eedc53cf02ae32e56c2b7ee0d7b
common.security.sha256       f1be92ba089ddaa35e2273dd6c7d66d712c85e313316a2f006786f383e9f686e
common.security.totp_secret  76F7GJ5PYJXYHYY7E5DMY2L6G6XGVSAL
```

| Ruta                          | Produce                                                                     | Ejemplo                                                            |
| :---------------------------- | :-------------------------------------------------------------------------- | :----------------------------------------------------------------- |
| `common.security.api_key`     | Llave de API (`tdc_` + 32 alfanuméricos)                | `tdc_cxmmn0eD60xEB5CLOilveNjDyxBcYaaM`                             |
| `common.security.jwt`         | JWT falso (encabezado base64url fijo por algoritmo + carga y firma al azar) | `eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.6LKo…`                       |
| `common.security.md5`         | Digest MD5 (32 caracteres hex en minúsculas)                                | `db3d24933e41cbafde844af6dddc769f`                                 |
| `common.security.otp`         | Código numérico de un solo uso (6 dígitos)                      | `874846`                                                           |
| `common.security.sha1`        | Digest SHA-1 (40 caracteres hex en minúsculas)                              | `313f20b6a4fb5eedc53cf02ae32e56c2b7ee0d7b`                         |
| `common.security.sha256`      | Digest SHA-256 (64 caracteres hex en minúsculas)                            | `f1be92ba089ddaa35e2273dd6c7d66d712c85e313316a2f006786f383e9f686e` |
| `common.security.totp_secret` | Secreto compartido TOTP (32 caracteres base32, RFC 4648 A–Z2–7) | `76F7GJ5PYJXYHYY7E5DMY2L6G6XGVSAL`                                 |

## Documentos, transporte, logística

Documentos de viaje de lectura mecánica (MRZ de ICAO 9303), VIN de vehículos y
contenedores de embarque ISO 6346. **Úselos cuando** un fixture se escanee o se pase por
OCR y tenga que satisfacer los dígitos de control compuestos del formato.

Las dos rutas de MRZ son de varias líneas: una tarjeta de identidad TD1 son tres líneas
de 30 caracteres, y un pasaporte TD3 son dos líneas de 44 caracteres, cada una con sus
dígitos de control compuestos de la ICAO:

`tdcv2 mrz.tdc`

```
common.docs.mrz.id_td1 (tarjeta de identidad, tres líneas de 30 caracteres):
I<UTOV80Y7XXNC58C1E31V2B6IGCXD
8402079F3111275UTOFP4DCM7IPY95
MILLER<<ADAM<<<<<<<<<<<<<<<<<<

common.docs.mrz.passport_td3 (pasaporte, dos líneas de 44 caracteres):
P<UTODOE<<JOHN<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<
22VVYEM7V0UTO9403280<3703276L73REEFL4AFXU642
```

Los códigos de una sola línea:

`tdcv2 transport.tdc`

```
common.vehicle.vin                  XJV8TB3B7W5726830
common.logistics.container_iso6346  PQXU6242844
```

| Ruta                                 | Produce                                                                                                    | Ejemplo             |
| :----------------------------------- | :--------------------------------------------------------------------------------------------------------- | :------------------ |
| `common.docs.mrz.id_td1`             | MRZ de tarjeta de identidad ICAO 9303 TD1 (tres líneas de 30 caracteres) con dígitos de control compuestos | _(vea arriba)_      |
| `common.docs.mrz.passport_td3`       | MRZ de pasaporte ICAO 9303 TD3 (dos líneas de 44 caracteres) con dígitos de control compuestos             | _(vea arriba)_      |
| `common.logistics.container_iso6346` | Código de contenedor ISO 6346 (propietario + categoría + serie de 6 dígitos + verificación mod-11)         | `PQXU6242844`       |
| `common.vehicle.vin`                 | Número de identificación vehicular (ISO 3779, 17 caracteres, verificación mod-11 ponderada; 10 → X)        | `XJV8TB3B7W5726830` |

## Números de teléfono

`common.phone.e164` elige un país al azar; cada país tiene además su propia ruta. Todas
emiten la forma E.164. **Úselas cuando** un fixture de contactos deba analizarse como un
número internacional válido.

Los números empiezan por prefijos en uso en el país, así que bibliotecas como libphonenumber
los aceptan. Hay tres rutas que son la excepción. `france.phone` y `united_kingdom.phone` usan
rangos reservados para la ficción, que esas bibliotecas rechazan, y `usa.phone` puede dar un
código de área más nuevo que las tablas de la biblioteca.

> [!CAUTION]
> **No llame ni escriba a estos números**
>
> Solo las rutas de teléfono de
> [la tabla de arriba](#rutas-que-nunca-dan-un-número-real) usan números reservados para la
> ficción. Las de EE. UU. y Canadá ponen ese número tras un código de área real, cualquiera de
> los guardados en `usa.phoneAreaCode` y `canada.phoneAreaCode`. Las demás rutas de teléfono
> unen un prefijo móvil real con dígitos al azar, así que el resultado puede ser un número en
> servicio, y el mensaje le llegaría a un desconocido. `common.phone.e164` mezcla los dos tipos:
> los de EE. UU., Canadá, el Reino Unido, Francia y Alemania están reservados para la ficción; los
> demás, no.

```xml
<gen type="template" value="usa.phone"/>
<gen type="template" value="common.phone.e164"/>
```

`tdcv2 phones.tdc`

```
usa.phone             +12605550194
canada.phone          +17785550122
united_kingdom.phone  +447700900211
germany.phone         +492214710347
france.phone          +33639984405
common.phone.e164     +5491126272479
```

| Ruta                   | Produce                                                                  | Ejemplo          |
| :--------------------- | :----------------------------------------------------------------------- | :--------------- |
| `argentina.phone`      | Móvil de Argentina, E.164 (+54 9 11…)                                    | `+5491154194180` |
| `brazil.phone`         | Móvil de Brasil, E.164 (+55 + DDD + 9…)                                  | `+5562940038023` |
| `canada.phone`         | Canadá, E.164 (código de área real, ficción 555-01XX)                    | `+17785550122`   |
| `common.phone.e164`    | Teléfono E.164, país al azar del conjunto                                | `+5491126272479` |
| `france.phone`         | Móvil de Francia, E.164 (rango de ficción de Arcep +33 6 39 98…)         | `+33639984405`   |
| `germany.phone`        | Alemania, E.164 (números reservados para películas, casi todos fijos)    | `+492214710347`  |
| `ireland.phone`        | Móvil de Irlanda, E.164 (rango de ficción de ComReg +353 89 011 0…)      | `+353890110427`  |
| `mexico.phone`         | México, E.164 (+52 + LADA, número nacional de 10 dígitos)                | `+527353382246`  |
| `poland.phone`         | Móvil de Polonia, E.164 (+48 y nueve dígitos)                            | `+48605295094`   |
| `russia.phone`         | Móvil de Rusia, E.164 (+7 9…)                                            | `+79962527739`   |
| `spain.phone`          | Móvil de España, E.164 (+34 6…)                                          | `+34631634932`   |
| `united_kingdom.phone` | Móvil del Reino Unido, E.164 (rango de ficción de Ofcom +44 7700 900xxx) | `+447700900211`  |
| `usa.phone`            | EE. UU., E.164 (código de área real, ficción 555-01XX)                   | `+12605550194`   |

## Números fiscales y de documentos por país

Cada país listado tiene sus propios números fiscales y de identidad, y algunos también
bancarios. La tabla dice cuáles llevan dígito de control. El conjunto de EE. UU. por sí solo
cubre la mayoría de las necesidades comunes:

```xml
<gen type="template" value="usa.docs.ssn"/>
<gen type="template" value="usa.tax.ein"/>
<gen type="template" value="usa.tax.itin"/>
```

`tdcv2 us-ids.tdc`

```
usa.docs.ssn             003060008
usa.tax.ein              678895040
usa.tax.itin             975531718
usa.finance.aba_routing  649946910
```

Los sistemas de salud numeran igual a sus médicos, hospitales y pacientes, y esos números
también llevan dígitos de control: el NPI con el que factura cada proveedor en EE. UU., el
número vitalicio del médico en Alemania y el número del seguro en la tarjeta sanitaria, el
RPPS y el FINESS franceses, la tarjeta del SUS brasileña:

```xml
<gen type="template" value="usa.docs.npi"/>
<gen type="template" value="germany.docs.lanr" specialty="28"/>
```

`tdcv2 health.tdc`

```
usa.docs.npi        1185286543
germany.docs.kvnr   C002080564
germany.docs.lanr   176240528
france.docs.rpps    10579255182
france.docs.finess  060053394
brazil.docs.cns     215078168060009
```

**Úselos cuando** un registro deba llevar un identificador de un país en el formato correcto
—un CPF brasileño, un PESEL polaco, un número de IVA alemán—. De los números fiscales y de
documentos, solo los dos de [la tabla de arriba](#rutas-que-nunca-dan-un-número-real) están
reservados para pruebas; cualquier otro puede pertenecer a una persona o empresa real. Por
dirección:

| Ruta                                | Produce                                                                                                                   | Ejemplo                |
| :---------------------------------- | :------------------------------------------------------------------------------------------------------------------------ | :--------------------- |
| `argentina.docs.dni`                | DNI argentino (número nacional de identidad de 8 dígitos, sin dígito de control)                                          | `43073935`             |
| `argentina.tax.cuil`                | CUIL argentino (prefijo de 2 dígitos + cuerpo de 8 dígitos + verificación mod-11 ponderada)                               | `27740275106`          |
| `argentina.tax.cuit`                | CUIT argentino (prefijo de 2 dígitos + cuerpo de 8 dígitos + verificación mod-11 ponderada)                               | `24574791010`          |
| `austria.tax.vat`                   | IVA / UID austriaco (ATU + 7 dígitos + dígito de control estilo Luhn)                                                     | `ATU55031548`          |
| `belgium.tax.vat`                   | IVA belga (BE + base de 8 dígitos + verificación mod-97)                                                                  | `BE0507916645`         |
| `bolivia.docs.ci`                   | Cédula de Identidad boliviana (número de 7 dígitos, sin dígito de control)                                                | `3991646`              |
| `bolivia.tax.nit`                   | NIT boliviano (número fiscal de 9 dígitos, sin dígito de control)                                                         | `252014061`            |
| `brazil.docs.cns`                   | Tarjeta de salud CNS brasileña (PIS válido + 000/001 + dígito mod-11 del Ministerio de Salud)                             | `215078168060009`      |
| `brazil.tax.cnpj`                   | CNPJ brasileño (raíz de 8 dígitos + sucursal de 4 dígitos + dos dígitos de control mod-11)                                | `25232116564552`       |
| `brazil.tax.cpf`                    | CPF brasileño (base de 9 dígitos + dos dígitos de control mod-11)                                                         | `14806904651`          |
| `bulgaria.tax.vat` | IVA búlgaro (BG + número de empresa de 9 dígitos con dígito de control mod-11 ponderado) | `BG140407108` |
| `canada.docs.sin`                   | SIN canadiense (8 dígitos + verificación Luhn)                                                                            | `585996796`            |
| `canada.tax.bn`                     | Número de Negocio canadiense (8 dígitos + verificación Luhn)                                                              | `972175467`            |
| `canada.tax.program_account`        | Cuenta de programa canadiense (BN + RC, RM, RP, RR o RT + referencia de 4 dígitos)                                        | `749208666RC6795`      |
| `chile.docs.run`                    | RUN chileno (cuerpo de 7 u 8 dígitos + verificación mod-11 ponderada cíclica, 10 → K)                                     | `271951701`            |
| `chile.tax.rut`                     | RUT chileno (cuerpo de 7 u 8 dígitos + verificación mod-11 ponderada cíclica, 10 → K)                                     | `90529471`             |
| `colombia.docs.cc`                  | Cédula de Ciudadanía colombiana (número de 8 a 10 dígitos, sin dígito de control)                                         | `74407968`             |
| `colombia.tax.nit`                  | NIT colombiano (cuerpo de 9 dígitos + verificación mod-11 con pesos primos, de derecha a izquierda)                       | `4444807433`           |
| `costa_rica.docs.cpf`               | Identificación de persona física costarricense (10 dígitos que empiezan con 0, sin dígito de control)                     | `0813694243`           |
| `costa_rica.tax.cpj`                | Identificación de persona jurídica costarricense (dígito de clase + tipo + serie de 6 dígitos, sin dígito de control)     | `4000813072`           |
| `croatia.tax.vat`                   | IVA / OIB croata (HR + base de 10 dígitos + verificación ISO 7064 MOD 11,10)                                              | `HR99570241890`        |
| `cyprus.tax.vat` | IVA chipriota (CY + 8 dígitos + letra de control mod-26) | `CY14305178Y` |
| `czechia.tax.vat` | IVA / DIC checo de una empresa (CZ + 7 dígitos + dígito de control mod-11 ponderado) | `CZ34040714` |
| `denmark.tax.vat`                   | IVA / CVR danés (DK + 7 dígitos + verificación mod-11 ponderada)                                                          | `DK54843836`           |
| `dominican_republic.docs.cedula`    | Cédula dominicana (cuerpo de 10 dígitos + dígito de control Luhn)                                                         | `96179414394`          |
| `dominican_republic.tax.rnc`        | RNC dominicano (cuerpo de 8 dígitos + verificación mod-11 ponderada)                                                      | `970897251`            |
| `ecuador.docs.ci`                   | Cédula ecuatoriana (provincia + carga útil de 9 dígitos + verificación mod-10)                                            | `2144971195`           |
| `ecuador.tax.ruc`                   | RUC ecuatoriano, forma de sociedad privada (provincia + 9 + verificación mod-11 ponderada + 001)                          | `0294486720001`        |
| `el_salvador.docs.dui`              | DUI de El Salvador (cuerpo de 8 dígitos + dígito de control mod-10 ponderado)                                             | `332432757`            |
| `el_salvador.tax.nit`               | NIT de El Salvador (municipio + DDMMAA + serie de 3 dígitos + verificación mod-11 ponderada, 14 dígitos)                  | `05130908162055`       |
| `estonia.tax.vat` | IVA / KMKR estonio (EE + 8 dígitos + dígito de control mod-10 ponderado) | `EE100404072` |
| `europe.tax.vat`                    | IVA de la UE, siempre en la forma alemana (DE + 8 dígitos, verificación iterativa mod-11/10)                              | `DE733515545`          |
| `finland.tax.vat`                   | IVA / ALV finlandés (FI + base de 7 dígitos + verificación mod-11 ponderada)                                              | `FI76372425`           |
| `france.docs.finess`                | Número de establecimiento de salud FINESS francés (departamento + 0 + 5 dígitos + Luhn)                                   | `060053394`            |
| `france.docs.rpps`                  | Número de profesional de salud RPPS francés (10 + 8 dígitos + verificación Luhn)                                          | `10579255182`          |
| `france.tax.siren`                  | SIREN francés (8 dígitos + verificación Luhn)                                                                             | `033948829`            |
| `france.tax.vat`                    | IVA francés (FR + clave mod-97 + SIREN con Luhn válido)                                                                   | `FR82250352820`        |
| `germany.docs.kvnr`                 | Número de seguro médico KVNR alemán (letra + 8 dígitos + verificación ponderada mod-10)                                   | `C002080564`           |
| `germany.docs.lanr`                 | Número de médico LANR alemán (6 dígitos + control 4/9 mod-10 + especialidad 01–69)                                        | `176240528`            |
| `germany.tax.vat`                   | IVA / USt-IdNr alemán (DE + 8 dígitos, verificación iterativa mod-11/10)                                                  | `DE641787309`          |
| `greece.tax.vat`                    | IVA / AFM griego (EL + base de 8 dígitos + verificación mod-11 ponderada y luego mod-10)                                  | `EL413288496`          |
| `guatemala.docs.cui`                | CUI de Guatemala (serie de 8 dígitos + verificación mod-11 ponderada + departamento y municipio reales)                   | `6306030060709`        |
| `guatemala.tax.nit`                 | NIT de Guatemala (serie de 6 a 8 dígitos + verificación mod-11 ponderada, 10 → K)                                         | `875988202`            |
| `honduras.docs.id`                  | Identidad nacional de Honduras (departamento + municipio + año + serie de 5 dígitos, sin dígito de control)               | `1801200568981`        |
| `honduras.tax.rtn`                  | RTN de Honduras (forma de la identidad hondureña de 13 dígitos + 1 dígito final, sin dígito de control)                   | `09281955957643`       |
| `hungary.tax.vat`                   | IVA / ANUM húngaro (HU + base de 7 dígitos + verificación mod-10 ponderada)                                               | `HU27025501`           |
| `ireland.tax.vat`                   | IVA irlandés (IE + 7 dígitos + letra de control mod-23)                                                                   | `IE4886572D`           |
| `italy.tax.vat`                     | IVA / Partita IVA italiano (IT + 10 dígitos + verificación Luhn)                                                          | `IT12124511358`        |
| `latvia.tax.vat` | IVA / PVN letón de una empresa (LV + 10 dígitos + dígito de control mod-11 ponderado) | `LV44040710178` |
| `lithuania.tax.vat` | IVA / PVM lituano (LT + 9 o 12 dígitos, el último un control mod-11 en dos pasadas) | `LT404071012` |
| `luxembourg.tax.vat` | IVA / TVA luxemburgués (LU + 6 dígitos + control mod-89 de dos dígitos) | `LU10075810` |
| `malta.tax.vat` | IVA maltés (MT + 6 dígitos + control mod-37 ponderado de dos dígitos) | `MT14040701` |
| `mexico.tax.rfc`                    | RFC de México (4 letras de persona o 3 de organización + AAMMDD + 2 caracteres de homoclave + carácter de control mod-11) | `TLT870426K69`         |
| `mexico.tax.rfc_org`                | RFC de México para una organización (3 letras + AAMMDD + 2 caracteres de homoclave + carácter de control mod-11)          | `ESV970818ZA1`         |
| `mexico.tax.rfc_person`             | RFC de México para una persona (4 letras + AAMMDD + 2 caracteres de homoclave + carácter de control mod-11)               | `QEHF820406TE1`        |
| `netherlands.tax.vat`               | IVA / BTW neerlandés de una empresa (NL + RSIN de 9 dígitos con verificación mod-11 + B + 01–99)                          | `NL498909955B30`       |
| `nicaragua.docs.cedula`             | Cédula de Nicaragua (municipio + DDMMAA + serie de 4 dígitos + letra de control, sin dígito de control)                   | `0051201752201B`       |
| `nicaragua.tax.ruc`                 | RUC de Nicaragua (forma de persona = forma de la cédula, sin dígito de control)                                           | `0041010962608F`       |
| `panama.docs.cedula`                | Cédula de Panamá, forma de ciudadano (provincia 1–13 + dos grupos de 1–9999, sin dígito de control)                       | `13187`                |
| `panama.tax.ruc`                    | RUC de Panamá, forma natural = forma de la cédula de ciudadano                                                            | `1221339`              |
| `paraguay.docs.ci`                  | Cédula de Identidad de Paraguay (número de 7 dígitos, sin dígito de control)                                              | `3254657`              |
| `paraguay.tax.ruc`                  | RUC de Paraguay (cuerpo de 7 dígitos de persona u 8 de organización + verificación mod-11 con pesos cíclicos)             | `919747108`            |
| `peru.docs.dni`                     | DNI de Perú (número nacional de identidad de 8 dígitos, sin dígito de control)                                            | `00124682`             |
| `peru.tax.ruc`                      | RUC de Perú (prefijo de 2 dígitos + cuerpo de 8 dígitos + dígito de control mod-11 ponderado)                             | `15278344671`          |
| `poland.docs.pesel`                 | PESEL polaco (fecha con siglo codificado + serie + dígito de sexo + verificación mod-10 ponderada)                        | `87212812168`          |
| `poland.tax.nip`                    | NIP polaco (9 dígitos + verificación mod-11 ponderada; rechaza control==10)                                               | `6047995975`           |
| `poland.tax.vat`                    | IVA polaco (PL + NIP)                                                                                                     | `PL8126284465`         |
| `portugal.tax.vat`                  | IVA / NIF portugués (PT + base de 8 dígitos + verificación mod-11 ponderada)                                              | `PT909207518`          |
| `romania.tax.vat` | IVA / CIF rumano (RO + número de empresa con dígito de control mod-11 ponderado) | `RO1185802` |
| `russia.bank.account`               | Cuenta bancaria rusa de 20 dígitos con clave de control mod-10 entre campos sobre la cola del BIK                         | `40702810299206214921` |
| `russia.bank.bik`                   | BIK ruso (9 dígitos: 04 + región + RKC + participante; sin suma de verificación)                                          | `047225281`            |
| `russia.bank.correspondent_account` | Cuenta corresponsal rusa (20 dígitos, incrusta la cola del BIK, clave mod-10 entre campos)                                | `30101810080720184177` |
| `russia.docs.snils`                 | SNILS ruso (9 dígitos + verificación mod-101 de dos dígitos)                                                              | `21804781661`          |
| `russia.geo.postal`                 | Índice postal ruso (6 dígitos, rango real 101000–692999)                                                                  | `326151`               |
| `russia.tax.inn_org`                | INN ruso de persona jurídica (10 dígitos, verificación mod-11 ponderada)                                                  | `6840437608`           |
| `russia.tax.inn_person`             | INN ruso de persona física (12 dígitos, dos verificaciones mod-11 ponderadas)                                             | `860084325267`         |
| `russia.tax.kpp`                    | KPP ruso (9 dígitos: oficina fiscal + motivo + serie; sin suma de verificación)                                           | `976244677`            |
| `russia.tax.ogrn`                   | OGRN ruso de persona jurídica (13 dígitos, verificación mod-11 sobre el número entero)                                    | `1691669019293`        |
| `russia.tax.ogrnip`                 | OGRNIP ruso de empresario individual (15 dígitos, verificación mod-13 sobre el número entero)                             | `361197456067674`      |
| `slovakia.tax.vat` | IVA / IC DPH eslovaco (SK + 10 dígitos, el número entero divisible por 11) | `SK1364071016` |
| `slovenia.tax.vat`                  | IVA / ID za DDV esloveno (SI + base de 7 dígitos + verificación mod-11 ponderada)                                         | `SI47349972`           |
| `spain.docs.dni`                    | DNI español (8 dígitos + letra de control mod-23)                                                                         | `73742916V`            |
| `spain.docs.nie`                    | NIE español (X/Y/Z + 7 dígitos + letra de control mod-23)                                                                 | `X3914405N`            |
| `spain.tax.cif`                     | CIF español (letra de tipo de entidad + 7 dígitos + dígito de control estilo Luhn)                                   | `A43753219`            |
| `spain.tax.vat`                     | IVA español (ES + CIF)                                                                                                    | `ESH50310499`          |
| `sweden.tax.vat`                    | IVA / Momsnr sueco (SE + base de 9 dígitos + verificación Luhn + el literal 01)                                           | `SE977841031701`       |
| `united_kingdom.docs.nino`          | Número de seguro nacional del Reino Unido (2 letras + 6 dígitos + sufijo A–D; sin suma de verificación)                   | `QQ995347B`            |
| `uruguay.docs.ci` | Cédula de Identidad de Uruguay (cuerpo de 7 dígitos + dígito de control mod-10 ponderado) | `14040719` |
| `uruguay.tax.rut` | RUT de Uruguay (cuerpo de 11 dígitos + verificación mod-11 ponderada) | `030407100018` |
| `usa.docs.npi`                      | Identificador Nacional de Proveedor (NPI) de EE. UU. (9 dígitos + Luhn sobre el prefijo 80840)                            | `1185286543`           |
| `usa.docs.ssn`                      | Número de seguro social de EE. UU. (área 001–899 excepto 666, grupo 01–99, serie 0001–9999; sin suma de verificación)                               | `003060008`            |
| `usa.finance.aba_routing`           | Número de ruta ABA de EE. UU. (8 dígitos + verificación mod-10 `[3,7,1]`)                                                 | `649946910`            |
| `usa.tax.ein`                       | Número de identificación patronal de EE. UU. (prefijo válido del IRS + 7 dígitos; sin suma de verificación)               | `678895040`            |
| `usa.tax.itin`                      | ITIN de EE. UU. (9 + 2 dígitos + grupo válido + 4 dígitos; sin suma de verificación)                                      | `975531718`            |
| `venezuela.docs.ci`                 | Cédula de Identidad de Venezuela (prefijo V/E + cuerpo de 7 u 8 dígitos, sin dígito de control)                           | `E7831675`             |
| `venezuela.tax.rif`                 | RIF de Venezuela (prefijo V/E/J/P/G + cuerpo de 8 dígitos + dígito de control mod-11 ponderado)                           | `V919623361`           |

## Cómo se construyen los dígitos de control

La lógica de la suma de verificación no está escondida en código compilado: cada paquete
calcula su dígito de control **de forma declarativa** con la etiqueta
[`<compute>`](./compute.md#top), justo al lado de los datos. Si un país cambia sus reglas,
usted edita el archivo de texto del paquete, no el motor. Los cuerpos de estos
identificadores se extraen con los generadores [`regex`](../generators/regex.md#top) y
[`number`](../generators/number.md#top), y luego `<compute>` agrega el dígito de control.
Vea [Paquetes de datos](../data-packs/overview.md#top) para saber cómo está estructurado un
paquete, y [Cree su propio paquete](../data-packs/writing-your-own.md#top) para agregar uno.

## Vea también

- **[Generador `template`](../generators/template.md#top)** — el recorrido guiado, más las familias de persona, fecha y localización.
- **[Referencia de generadores](./generators.md#top)** — todos los `type` de `<gen>`.
- **[Referencia de `<compute>`](./compute.md#top)** — cómo se definen los dígitos de control.
- **[Paquetes de datos](../data-packs/overview.md#top)** — dónde viven los datos de los identificadores y cómo agregar los suyos.

---

← Anterior: [Valores integrados](./builtins.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Códigos de error](./errors.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/reference/identifiers)**
