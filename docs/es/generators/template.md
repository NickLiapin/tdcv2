<a name="top"></a>

[English](../../generators/template.md#top) · [Русский](../../ru/generators/template.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/generators/template)**

← Anterior: [number](./number.md#top) · **[Contenido](../README.md#top)** · Siguiente: [File](./file.md#top) →

---

# El generador `template`

**Úselo cuando** necesite datos realistas «del mundo real» —nombres, fechas de
nacimiento, países— o identificadores técnicos —UUID, correos, IBAN, números
fiscales— que no quiera inventar a mano. `type="template"` saca el valor de una
fuente integrada; el atributo [`value`](../reference/attributes.md#top) es una **ruta con
puntos** que selecciona cuál, y muchas plantillas respetan el
[locale](../core-concepts/configuration.md#top).

Una ruta desconocida es `TDC071`: `tdcv2 check` la reporta antes de generar una sola
fila, con el valor ofensivo subrayado y la ruta real más cercana como sugerencia.

> [!NOTE]
> **Las salidas son ilustrativas**
>
> Los valores que se muestran en esta página vienen de un `seed` fijo, así que son
> reproducibles, pero las cadenas exactas pueden diferir entre versiones del núcleo.
> Tómelos como ejemplos de la _forma_, no como garantías.

## Por qué no una lista simple

Con [`text`](text.md#top) tendría que **escribir** los nombres a mano — una lista corta
que se repite y que no está localizada. `template` en cambio mete la mano en un
enorme conjunto integrado, en el idioma correcto, sin una sola línea de datos en su
configuración. Los ejemplos de esta página usan `local="es"`; instale antes el paquete
español: `tdcv2 pack add es`.

```xml
<sequence name="Manual"><gen type="text" value="Juan,María,Ana"/></sequence>
<sequence name="Tpl"><gen type="template" value="person.male.firstName"/></sequence>
```

`tdcv2 demo.tdc (local=es)`

```
manual=Juan    template=Enrique
manual=Ana     template=Elpidio
manual=Ana     template=Jairo
manual=María   template=Edmundo
manual=María   template=Isidro
```

La lista manual da vueltas sobre los mismos tres valores; la plantilla toma de un
conjunto integrado grande.

## Una persona completa y coherente

Varias plantillas juntas construyen un registro consistente: primero se saca el
género, y el nombre se toma de manera que coincida con él a través de
[`parent`](../core-concepts/sequences.md#top). La línea final se arma en un bloque
[`<data>`](../core-concepts/output-formatting.md#top):

```xml
<env count="6" seed="demo" local="es">
  <sequence name="Gender"><gen type="template" value="person.gender"/></sequence>
  <sequence name="Man" parent="Gender.Hombre">
    <gen name="First" type="template" value="person.male.firstName"/>
    <gen name="Last"  type="template" value="person.lastName"/>
  </sequence>
  <sequence name="Woman" parent="Gender.Mujer">
    <gen name="First" type="template" value="person.female.firstName"/>
    <gen name="Last"  type="template" value="person.lastName"/>
  </sequence>
  <sequence name="Bday">
    <gen type="template" value="person.b_day" youngest="18" oldest="70" format="DD.MM.YYYY"/>
  </sequence>
</env>
```

`tdcv2 person.tdc`

```
Hombre: Armando Peña, 27.08.1986
Hombre: Calixto Flores, 09.03.1989
Hombre: Onésimo Pagán, 11.12.1978
Mujer: Balbina Corral, 05.08.1959
Mujer: Lucía Reina, 16.08.1992
Hombre: Fortunato Manzano, 06.08.1969
```

Las filas masculinas reciben nombres masculinos y las femeninas nombres femeninos — y
nada de eso se escribió a mano. El resto de esta página recorre cada familia de
plantillas con salida real.

## Datos de personas

| Ruta                      | Produce                                         | Depende del locale |
| :------------------------ | :---------------------------------------------- | :----------------: |
| `person.male.firstName`   | Un nombre de pila masculino                     |         sí         |
| `person.female.firstName` | Un nombre de pila femenino                      |         sí         |
| `person.lastName`         | Un apellido (vea la nota de abajo)              |         sí         |
| `person.male.diagnosis`   | Un diagnóstico masculino + los comunes          |         sí         |
| `person.female.diagnosis` | Un diagnóstico femenino + los comunes           |         sí         |
| `person.gender`           | Un género al azar; la etiqueta viene del locale |         sí         |
| `person.b_day`            | Una fecha de nacimiento en el formato dado      |  solo el formato   |

Las seis primeras vienen en todos los paquetes de idioma del registro; la lista está en el
[catálogo](../data-packs/catalogue.md#top). **Con el programa solo viene `en`.** Instale
cualquier otro idioma antes de usarlo, por ejemplo `tdcv2 pack add es`
([Instalar paquetes](../data-packs/installing-packs.md#top)). Un locale sin paquete instalado
recibe [TDC217](../reference/errors.md#top), que nombra los locales que sí traen la ruta. Una
variante regional como `en-gb` lee el paquete de su idioma.

> [!NOTE]
> **Apellidos que cambian según el género**
>
> En la mayoría de los idiomas `person.lastName` es una sola lista para todos. Donde el apellido
> cambia según el género, como en polaco, checo o lituano, contiene la forma que lleva un hombre,
> y `person.female.lastName` la que lleva una mujer.
>
> El ruso (`ru`) y el ucraniano (`uk`) son distintos: allí `person.lastName` contiene solo los
> apellidos iguales para un hombre y una mujer. Los que cambian están en
> `person.male.lastName` y `person.female.lastName`.

### Nombres de pila — masculinos y femeninos

El mismo generador, una ruta por género:

```xml
<sequence name="M"><gen type="template" value="person.male.firstName"/></sequence>
<sequence name="F"><gen type="template" value="person.female.firstName"/></sequence>
```

`tdcv2 names.tdc (local=es)`

```
male=Jesús      female=Elisa
male=Agustín    female=Araceli
male=Elías      female=Amanda
male=Hugo       female=Patricia
male=Santiago   female=Daniela
male=Cosme      female=Josefina
```

Use dos rutas separadas cuando el género de la fila ya está fijo (como en el ejemplo
del registro coherente de arriba). Eche mano de un solo sorteo de
[`person.gender`](#persongender--una-etiqueta-que-depende-del-locale) primero cuando
quiera que el género mismo se elija al azar.

### Apellidos y diagnósticos

`person.lastName` y las rutas con género `person.*.diagnosis` funcionan igual: elija
la ruta y obtenga un valor del conjunto:

```xml
<sequence name="L"><gen type="template" value="person.lastName"/></sequence>
<sequence name="D"><gen type="template" value="person.male.diagnosis"/></sequence>
```

`tdcv2 patient.tdc (local=es)`

```
last=Cáceres     diagnosis=Criptorquidia
last=Valverde    diagnosis=Pancreatitis crónica
last=Zepeda      diagnosis=Criptorquidia
last=Coronado    diagnosis=Hiperplasia prostática benigna
last=Rodas       diagnosis=Fimosis
last=Godoy       diagnosis=Varicocele
```

Los conjuntos de diagnósticos tienen género por realismo —`person.female.diagnosis`
saca de una lista específica de mujeres mezclada con padecimientos comunes—, y por eso
siguen la misma división `male` / `female` que los nombres de pila. Úselos para
fixtures médicos sintéticos donde la etiqueta nada más tiene que _parecer_ plausible,
no ser clínicamente exacta.

### `person.gender` — una etiqueta que depende del locale

`person.gender` no es una cadena fija `Male` / `Female`: devuelve la etiqueta de la
lista del locale activo (más o menos un reparto 50/50). Esas cadenas exactas son las
que se pasan como clave en [`parent`](../core-concepts/sequences.md#top), así que cambiar
de locale cambia la clave contra la que se hace la coincidencia:

```xml
<sequence name="Gender"><gen type="template" value="person.gender"/></sequence>
```

`tdcv2 gender.tdc (localización: es vs en vs ru)`

```
local="es"     local="en"     local="ru"
Mujer          Female         женщина
Mujer          Female         женщина
Mujer          Female         женщина
Hombre         Male           мужчина
Mujer          Female         женщина
Hombre         Male           мужчина
```

El sorteo es el mismo en las tres columnas — lo único que cambia es la etiqueta que
sale del paquete del locale. Con `local="es"` las claves son `Hombre` / `Mujer`, con
`local="en"` son `Male` / `Female` y con `local="ru"` son `мужчина` / `женщина`. Use
`parent="Gender.Hombre"` en el primer caso, `parent="Gender.Male"` en el segundo y
`parent="Gender.мужчина"` en el tercero.

### Localización — una ruta, tres idiomas

La dirección no cambia — lo único que cambia es
[`local`](../core-concepts/configuration.md#top) en `<env>`. Aquí está
`person.male.firstName` + `person.lastName` renderizado en español, en inglés y en
ruso, para mostrar la **misma configuración** produciendo salida localizada:

`tdcv2 names.tdc (localización: es vs en vs ru)`

```
local="es"           local="en"           local="ru"
Cirilo Cáceres       Michael Brown        Лев Гончар
Serafín Valverde     Robert Smith         Иван Дурново
Rogelio Zepeda       John Jones           Егор Дурново
Eduardo Coronado     David Williams       Антон Черных
Iván Rodas           William Garcia       Богдан Живаго
Ernesto Godoy        James Johnson        Валентин Кравчук
```

Las columnas en inglés y en ruso son una demostración de localización — el punto es
que una misma dirección se mapea al paquete de datos que el locale seleccione. `en`
es el predeterminado si no pone `local`.

## Ubicación

| Ruta               | Produce           | Depende del locale |
| :----------------- | :---------------- | :----------------: |
| `location.country` | Un nombre de país |         sí         |

```xml
<sequence name="C"><gen type="template" value="location.country"/></sequence>
```

`tdcv2 country.tdc (local=es)`

```
Kirguistán
Islas Malvinas
Wallis y Futuna
Venezuela
Chipre
Kazajistán
```

El nombre sale en el idioma del locale activo — `Kirguistán` bajo `es`, `Kyrgyzstan`
bajo `en`, `Киргизия` bajo `ru`. Ojo: las listas no miden lo mismo — cada paquete nombra los
países para los que su idioma tiene nombre —, así que una misma semilla no cae en el mismo
país en los tres locales; lo que se conserva es la reproducibilidad dentro de cada uno.

> [!NOTE]
> **Cada locale que tiene un paquete**
>
> `location.country` viene en todos los paquetes de idioma del registro. Las listas no son todas
> del mismo largo: un paquete nombra los países para los que su idioma tiene nombre, así que la
> más corta tiene un par de docenas y la inglesa 237. Un locale sin paquete instalado no tiene
> lista: ahí la ruta es un error, no un paso silencioso al inglés.

No existe `location.city`. Las ciudades, las regiones y los códigos postales viven bajo
[`geo.*`](#geo--geografía-de-los-paquetes-de-país) — la sección siguiente — porque vienen de
un paquete de **país** y no de uno de idioma.

### Ocho de esos países llevan una coma

`Congo, Republic of (Brazzaville)`, `Korea, Republic of (South Korea)`,
`Micronesia, Federal States of` — ocho de las 237 entradas en inglés están escritas como las
escribe la lista ISO, con el calificativo después de una coma. Puestas tal cual en una línea
CSV, parten la fila:

```xml
<line><data>${{Id}},${{Country}}</data></line>
```

`tdcv2 csv.tdc — la fila 2 tiene ahora tres campos, no dos`

```
1,Mongolia
2,Korea, Republic of (South Korea)
3,India
```

El motor ya responde a esto. El filtro
[`csv`](../core-concepts/output-formatting.md#top) entrecomilla el valor, y lo hace **siempre**
en vez de decidir cuándo: quien lee la salida ve una sola regla aplicada a todas las filas,
en lugar de adivinar qué valores resultaron especiales.

```xml
<line><data>${{Id}},${{Country|csv}}</data></line>
```

`tdcv2 csv.tdc — las mismas tres filas, y la 2 vuelve a ser un campo`

```
1,"Mongolia"
2,"Korea, Republic of (South Korea)"
3,"India"
```

Cualquier valor de un paquete puede llevar una coma: el nombre de una empresa, una calle, un
puesto de trabajo. `csv` es la respuesta para todos ellos, y una columna de países es
sencillamente donde usted se lo encuentra primero.

## `geo.*` — geografía de los paquetes de país

`location.*` es el paquete de **idioma** hablando: nombres de países en el idioma del lector.
En `geo.*` hay dos clases de datos. Unas rutas vienen del paquete de idioma: una lista de
países ponderada por cuánta gente vive en ellos, las capitales y las monedas. Las demás vienen
de un paquete de **país**: los lugares dentro de un país.

| Ruta                          | De dónde viene    | Qué produce                                     |
| :---------------------------- | :---------------- | :---------------------------------------------- |
| `geo.country`                 | paquete de idioma | Un país, **ponderado por población**            |
| `geo.capitalByCountry.<País>` | paquete de idioma | La capital de ese país |
| `geo.currencyByCountry.<País>` | paquete de idioma | La moneda de ese país, por nombre |
| `geo.currencyCodeByCountry.<País>` | paquete de idioma | La moneda de ese país, como código ISO |
| `geo.direction` | paquete de idioma | `North`, `Southeast`, `West-Southwest`, … en el idioma del paquete |
| `<país>.geo.city`             | paquete de país   | Una ciudad de ese país                          |
| `<país>.geo.<división>`       | paquete de país   | Una división, **con la palabra de ese país**    |
| `<país>.geo.<código postal>`  | paquete de país   | Un código postal, también con su propia palabra |
| `<país>.geo.streetName`       | paquete de país   | El nombre de una calle                          |

Las tres rutas `…ByCountry` terminan en el nombre de un país, escrito como lo escribe
`geo.country`: `geo.capitalByCountry.Argentina` da `Buenos Aires`. Para que siga a un país
sorteado, ponga ahí su secuencia: `value="geo.capitalByCountry.${{Country}}"`
([Datos coherentes](../guides/coherent-data.md#top)). Una dirección así acepta los mismos atributos que
una fija.

No todos los paquetes de idioma traen las cinco filas: `en` y `ru` sí, `es` no. Pida
`geo.country` con `local="es"` y la ejecución se detiene con TDC217, nombrando los locales que
sí lo traen.

Instale un paquete de país antes de usarlo: `tdcv2 pack add mexico`. Con el programa solo viene
`usa`. **Un paquete de país nombra sus divisiones como las nombra ese país**, así que la última
parte de la ruta cambia de un país a otro:

| Hoja | Ejemplos |
| :--- | :------- |
| `geo.city` | Casi todos los paquetes de país |
| `geo.postalCode`, `geo.zip`, `geo.postcode`, `geo.cep` | `germany.geo.postalCode`, `usa.geo.zip`, `united_kingdom.geo.postcode`, `brazil.geo.cep` |
| `geo.region` | `france.geo.region`, `italy.geo.region` |
| `geo.province` | `canada.geo.province`, `spain.geo.province` |
| `geo.state`, `geo.county` | `usa.geo.state`, `usa.geo.county` |
| `geo.district`, `geo.municipality` | `turkey.geo.district`, `norway.geo.municipality` |
| `geo.department`, `geo.canton`, `geo.prefecture` | `colombia.geo.department`, `switzerland.geo.canton`, `japan.geo.prefecture` |
| `geo.streetName`, `geo.streetNamed` | `usa.geo.streetName`, y `usa.geo.streetNamed` solo para calles con nombre, sin números |

Por eso `usa.geo.province` no es una ruta: Estados Unidos tiene `usa.geo.state` y
`usa.geo.zip`.

**Adivinar es la forma prevista de averiguarlo.** Escriba la hoja que espera y ejecute
`check` — el diagnóstico enumera lo que hay de verdad:

`tdcv2 check geo.tdc`

```
error[TDC071]: unknown template path "usa.geo.province"
 --> geo.tdc:4:35
  |
4 |       <gen type="template" value="usa.geo.province"/>
  |                                   ^^^^^^^^^^^^^^^^
  |
note: Beside it: usa.geo.city, usa.geo.county, usa.geo.state, usa.geo.stateAbbr, usa.geo.streetName, usa.geo.streetNamed, … (1 more).

aborted: 1 error
```

Lea [Paquetes de datos](../data-packs/overview.md#top) para saber qué trae un país concreto.

### `location.country` y `geo.country` son listas distintas

Las dos son reales, y responden preguntas distintas:

```xml
<sequence name="Flat"><gen type="template" value="location.country"/></sequence>
<sequence name="Weighted"><gen type="template" value="geo.country"/></sequence>
<sequence name="City"><gen type="template" value="usa.geo.city"/></sequence>
```

`tdcv2 geo.tdc (count=5, local=en)`

```
Burundi | Indonesia | Los Angeles
Singapore | China | New York
Congo, Republic of (Brazzaville) | India | Phoenix
Estonia | China | Chicago
Cyprus | United States | Houston
```

`location.country` sortea **uniformemente entre 237** nombres, así que Burundi sale tanto
como China. Eso es lo que usted quiere cuando la columna significa "un país cualquiera": una
prueba a la que no le importa cuál.

`geo.country` sortea entre **36 países ponderados por población**, así que China e India
salen a menudo y la cola rara vez. Eso es lo que usted quiere cuando la columna debe
parecerse a una cartera de clientes. Países uniformes en una tabla de clientes son la señal
más clara de que los datos están generados.

Ninguna de las dos es más correcta. Elija aquella cuya pregunta coincida con su columna.

## Fechas

Ambas plantillas de fecha comparten los tokens de formato (y los `L` / `LL` que
dependen del locale) del [generador `date`](date.md#formato-de-la-salida).

### `person.b_day` — una fecha de nacimiento

| Atributo    | Por omisión   | Descripción                                      |
| :---------- | :------------ | :----------------------------------------------- |
| `oldest`    | `80`          | Edad máxima, en años                             |
| `youngest`  | `10`          | Edad mínima, en años                             |
| `format`    | `L`           | Formato de salida (formato de fecha de TDC)      |
| `local`     | del `<env>`   | Locale para los formatos localizados (`L`, `LL`) |
| `precision` | `millisecond` | `day`, `second` o `millisecond`                  |

Úsela cada vez que un registro necesite una fecha de nacimiento acotada por edad — la
ventana `youngest` / `oldest` mantiene a todos dentro de una franja de edad creíble.

> [!NOTE]
> **La misma fecha de nacimiento, dos valores por omisión**
>
> `person.b_day` y [`<gen type="date" value="birth">`](date.md#un-cumpleaños-con-valuebirth)
> calculan lo mismo a partir de la misma ventana de edad, y su valor por omisión difiere:
> la plantilla saca un **milisegundo**, el generador de fechas un **día**. Con un formato
> sin hora no se nota. Pida la hora y la diferencia es el valor entero:
>
> ```
> person.b_day                  1976-07-06 11:28:39.539
> <gen type="date" value="birth">  1999-01-21 00:00:00.000
> ```
>
> Escriba `precision="day"` en la plantilla cuando una fecha de nacimiento deba ser una
> fecha y nada más. No es solo cosmético: redondear al día puede mover el valor a la fecha
> vecina, así que las dos precisiones no siempre dan el mismo día.

```xml
<gen type="template" value="person.b_day" youngest="18" oldest="65" format="YYYY-MM-DD"/>
```

`tdcv2 bday.tdc`

```
1997-07-03
1988-10-22
2000-09-12
1987-08-06
1972-10-18
1984-06-09
```

#### Nombres de mes localizados con `LL`

El formato `LL` escribe el mes como palabra en el idioma del locale — la fecha de
fondo es idéntica, lo único que cambia es cómo se escribe:

`tdcv2 bday.tdc (format=LL, localization: en vs ru)`

```
local="en"            local="ru"
November 18, 1999     18 ноября 1999 г.
February 22, 1973     22 февраля 1973 г.
April 15, 1999        15 апреля 1999 г.
April 30, 1971        30 апреля 1971 г.
June 17, 1986         17 июня 1986 г.
September 17, 1988    17 сентября 1988 г.
```

### `date.range` — una fecha de un rango

| Atributo    | Por omisión | Descripción                                  |
| :---------- | :---------- | :------------------------------------------- |
| `range`     | —           | **Obligatorio.** `"YYYY.MM.DD - YYYY.MM.DD"` |
| `format`    | `L`         | Formato de salida                            |
| `local`     | del `<env>` | Locale para los formatos localizados         |
| `precision` | `day`       | `day`, `second` o `millisecond`              |

`range` acepta esa escritura y ninguna otra: dos fechas con **puntos**, separadas por
un guion. La escritura `"2020-01-01..2020-12-31"` —la que usa `<gen type="date">`— se
rechaza con [TDC073](../reference/errors.md#top) en vez de leerse mal en silencio.

Úsela para cualquier fecha que no sea de nacimiento —la fecha de un pedido, un
registro de alta, un evento—, donde quiera un sorteo uniforme entre dos límites
explícitos.

```xml
<gen type="template" value="date.range" range="2020.01.01 - 2025.12.31" format="DD.MM.YYYY"/>
```

`tdcv2 event.tdc`

```
29.08.2024
20.07.2023
25.01.2025
25.05.2023
04.07.2021
29.12.2022
```

La misma localización con `LL` aplica también aquí — cambie a `format="LL"` y el mes
se imprime como palabra en el locale activo (`December 8, 2023` con `en`,
`8 декабря 2023 г.` con `ru`).

#### Una marca de tiempo en vez de una fecha

Por omisión el sorteo se ajusta al **día**, así que un formato que pide hora imprime
medianoche en cada fila. `precision="second"` sortea también la hora del día:

```xml
<gen type="template" value="date.range" range="2020.01.01 - 2025.12.31"
     precision="second" format="YYYY-MM-DD HH:mm:ss"/>
```

`tdcv2 event.tdc (precision=second)`

```
2024-08-10 07:59:57
2021-01-22 23:48:52
2021-06-06 17:44:00
2025-12-17 04:31:37
```

Es el espejo de la nota sobre `person.b_day` de arriba: el cumpleaños por omisión es
**milisegundo** y un rango es **día**, así que cada uno necesita la corrección
contraria cuando quiere el otro comportamiento.

## Identificadores técnicos

El mismo `type="template"` también construye **identificadores algorítmicos** — UUID,
correos, IBAN, números de tarjeta, números fiscales y de documentos con dígito
verificador. Dos reglas de nomenclatura:

- Los identificadores **globales** llevan el prefijo `common.` — `common.id.uuid`,
  `common.finance.iban`, `common.payment.card.pan`, `common.phone.e164`.
- Los **específicos de un país** empiezan con el nombre del país — `usa.docs.ssn`,
  `usa.tax.ein`, `brazil.tax.cpf`, `poland.docs.pesel`.

### Por qué esto no son solo dígitos al azar

La mayoría de los identificadores «con pinta de número» llevan un **dígito
verificador** calculado a partir del resto del número (Luhn, mod-11, ISO 7064, …).
Diez dígitos al azar reprueban la primerísima validación de formato, así que las
pruebas construidas sobre ellos no sirven de nada. Estas plantillas calculan el dígito
verificador, así que el valor **pasa su checksum**.

> [!CAUTION]
> **Un número válido puede ser el de alguien**
>
> El resto del número se sortea al azar, así que un SSN, un CPF, un PESEL, un número fiscal, un
> IBAN o un teléfono generado **puede pertenecer a una persona o empresa real**. No llame ni
> escriba a los teléfonos generados, no envíe dinero a las cuentas generadas y no presente los
> identificadores generados a un servicio real. Solo unas pocas rutas usan un rango apartado para
> ejemplos o pruebas:
> [Rutas que nunca dan un número real](../reference/identifiers.md#rutas-que-nunca-dan-un-número-real).

### IDs e internet

```xml
<gen type="template" value="common.id.uuid"/>
<gen type="template" value="common.id.ulid"/>
<gen type="template" value="common.internet.email"/>
<gen type="template" value="common.internet.ipv4"/>
<gen type="template" value="common.system.semver"/>
```

`tdcv2 ids.tdc`

```
common.id.uuid          b04b0159-d6a6-441f-b3cb-8941d2742bd0
common.id.ulid          609Q13BKAVCMD292YSS7RQ1HK9
common.internet.email   uak1benwm6@fixture-odkd82.test
common.internet.ipv4    192.168.102.101
common.system.semver    7.0.7
```

Los correos y dominios usan TLD reservados por la IANA (`.test`, `.invalid`,
`.example`) y las IP usan rangos privados, así que no llegan a un buzón, un sitio o un
equipo real. También están disponibles: `common.id.nanoid`,
`common.id.object_id`, `common.internet.url`, `common.internet.mac`,
`common.internet.slug`, `common.internet.username`.

### Finanzas y pagos

```xml
<gen type="template" value="common.finance.iban"/>
<gen type="template" value="common.finance.bic"/>
<gen type="template" value="common.payment.card.pan"/>
<gen type="template" value="usa.finance.aba_routing"/>
```

`tdcv2 finance.tdc`

```
common.finance.iban       DE68702701363846402097
common.finance.bic        SAHTDENW5OW
common.payment.card.pan   4242420270136385
usa.finance.aba_routing   650270138
```

El IBAN lleva una verificación ISO 7064 mod-97 válida, el PAN de la tarjeta una verificación
Luhn válida, y el número de ruteo ABA una verificación mod-10 `[3,7,1]` válida. El PAN empieza
por `411111` o `424242`, pero eso no lo convierte en una tarjeta de prueba: para el modo de
prueba de un proveedor de pagos, use los números exactos que publica ese proveedor.

### Productos y dispositivos

```xml
<gen type="template" value="common.book.isbn13"/>
<gen type="template" value="common.product.ean13"/>
<gen type="template" value="common.device.imei"/>
<gen type="template" value="common.vehicle.vin"/>
```

`tdcv2 products.tdc`

```
common.book.isbn13     9790270136387
common.product.ean13   7027013638467
common.device.imei     702701363846407
common.vehicle.vin     0AK1BDNX8L5640209
```

También están disponibles: `common.book.isbn10`, `common.product.gtin14`,
`common.product.upc_a`, `common.periodical.issn`, `common.device.iccid`.

### Seguridad y hashes

```xml
<gen type="template" value="common.security.api_key"/>
<gen type="template" value="common.security.otp"/>
<gen type="template" value="common.security.sha256"/>
<gen type="template" value="common.git.sha"/>
```

`tdcv2 security.tdc`

```
common.security.api_key   tdc_i1Hk26NbKrPdP5H5xnmFlk3XbH5rBSI9
common.security.otp       702701
common.security.sha256    b04b01595d6a6141fcc3cb08941d2742bd0800d71700...
common.git.sha            b04b01595d6a6141fcc3cb08941d2742bd0800d7
```

También están disponibles: `common.security.jwt`, `common.security.md5`,
`common.security.sha1`, `common.security.totp_secret`.

### Números telefónicos

`common.phone.e164` elige un país al azar; cada país tiene además su propia ruta. Todas emiten
la forma E.164. Las de Estados Unidos, Canadá, el Reino Unido, Irlanda, Francia y Alemania usan
números reservados para la ficción, como `555-0100` a `555-0199` tras un código de área real de EE. UU. **La mayoría de
las demás construye números móviles corrientes que pueden estar en servicio**, y
`common.phone.e164` mezcla los dos tipos, así que nunca llame ni escriba a ellos:

```xml
<gen type="template" value="usa.phone"/>
<gen type="template" value="common.phone.e164"/>
```

`tdcv2 phones.tdc`

```
usa.phone           +16455550143
usa.phone           +13155550169
common.phone.e164   +525583046224
common.phone.e164   +447700900302
```

### Números fiscales y de documentos nacionales

Cada país tiene sus propios números fiscales y de documentos. El conjunto de Estados Unidos por
sí solo cubre la mayoría de las necesidades comunes. El SSN, el EIN y el ITIN no llevan dígito
verificador; el programa sigue solo su estructura:

```xml
<gen type="template" value="usa.docs.ssn"/>
<gen type="template" value="usa.tax.ein"/>
<gen type="template" value="usa.tax.itin"/>
<gen type="template" value="usa.geo.zip"/>
```

`tdcv2 us-ids.tdc`

```
usa.docs.ssn   690070001
usa.tax.ein    750270136
usa.tax.itin   970620136
usa.geo.zip    77093
```

Otros países siguen el mismo patrón — `mexico.docs.curp`, `mexico.tax.rfc`,
`mexico.finance.clabe`, `spain.docs.dni`, `brazil.tax.cpf`, `poland.docs.pesel` — una vez
instalado su paquete: `tdcv2 pack add mexico`. El [catálogo](../data-packs/catalogue.md#top)
enumera todas las direcciones, país por país:

```xml
<gen type="template" value="mexico.docs.curp"/>
<gen type="template" value="mexico.tax.rfc"/>
<gen type="template" value="mexico.finance.clabe"/>
<gen type="template" value="mexico.docs.nss"/>
```

`tdcv2 mx-ids.tdc`

```
mexico.docs.curp       PANP600906HCSDBT38
mexico.tax.rfc         REVM030514AW1
mexico.finance.clabe   103942461994603599
mexico.docs.nss        20419418189
```

La CURP lleva su dígito verificador mod-10 (pesos 18..2), la CLABE su verificación
mod-10 `[3,7,1]`, y el RFC su carácter de control mod-11. Todos pasan la validación de
formato, y cualquiera puede corresponder a una persona real.

### Parámetros

Muchos identificadores aceptan **parámetros**: se pasan como atributos comunes y
corrientes en [`<gen>`](../reference/tags.md#top). Cualquier parámetro que omita se saca
al azar; el que fije queda clavado en todas las filas. Por ejemplo, fijando el dominio
del correo:

```xml
<gen type="template" value="common.internet.email" domain="example.test"/>
```

`tdcv2 email.tdc`

```
u99o89qpeo@example.test
pk9p3g482c@example.test
vyjs5yc5n2@example.test
oau8cd92kv@example.test
g2z4nh4999@example.test
```

Los generadores de país toman sus propios parámetros —un código de oficina fiscal, un
`sex`, un prefijo— y el dígito verificador siempre se recalcula para seguir siendo
válido. Cuáles parámetros acepta una ruta dada lo define el
[paquete de datos](../data-packs/overview.md#top) que está detrás: cada
`<sequence name="…">` local del paquete es un parámetro. Un parámetro equivocado es
un error claro (`TDC072`), nunca silencioso — TDC le dice qué acepta realmente esa
ruta. Con `${{…}}` en la dirección, un parámetro se rechaza cuando no lo acepta ninguno de los
paquetes que puede nombrar.

> [!NOTE]
> **Solo dígitos**
>
> Los números de EE. UU. salen como dígitos sin más. Para imprimir separadores, añada una
> [máscara](../guides/masks-and-case.md#top): `mask="xxx-xx-xxxx"` convierte `691768257` en
> `691-76-8257`.

### Cómo se construyen los dígitos verificadores

La lógica del checksum no está escondida en código compilado: cada paquete calcula su
dígito verificador de forma **declarativa** con la etiqueta
[`<compute>`](../reference/compute.md#top), justo al lado de los datos. Si un país cambia
sus reglas, se edita el archivo de texto del paquete, no el motor. Vea
[Paquetes de datos](../data-packs/overview.md#top) para saber cómo está estructurado un
paquete.

## Dónde viven los datos de las plantillas

En [paquetes de datos](../data-packs/overview.md#top): archivos de texto corrientes, uno por ruta.
Con el programa vienen tres: `common`, `en` y `usa`. Cualquier otro idioma o país se instala
con un comando:

```sh
tdcv2 pack add es mexico
```

También puede escribir el suyo. Una lista de valores en un archivo de texto se convierte en una
ruta propia, y un generador con dígitos verificadores también puede vivir en un paquete: vea
[Escribir su propio paquete](../data-packs/writing-your-own.md#top).

## Vea también

- **[Date](date.md#top)** — los tokens de formato que usan estas plantillas de fecha.
- **[`<compute>`](../reference/compute.md#top)** — cómo se definen los checksums.
- **[Referencia: generadores](../reference/generators.md#top)** — el catálogo completo de identificadores.
- **[Paquetes de datos](../data-packs/overview.md#top)** — de dónde vienen los datos de las plantillas y cómo agregar los suyos.

---

← Anterior: [number](./number.md#top) · **[Contenido](../README.md#top)** · Siguiente: [File](./file.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/generators/template)**
