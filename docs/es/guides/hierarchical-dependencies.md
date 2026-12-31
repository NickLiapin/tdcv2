<a name="top"></a>

[English](../../guides/hierarchical-dependencies.md#top) · [Русский](../../ru/guides/hierarchical-dependencies.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/guides/hierarchical-dependencies)**

← Anterior: [Un pack leído línea por línea](../compute/walkthrough.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Datos coherentes y relacionales](./coherent-data.md#top) →

---

# Dependencias jerárquicas

Esta es la característica estrella de TDC. Los generadores de datos falsos comunes
llenan cada campo de forma independiente. TDC puede enlazar
[secuencias](../core-concepts/sequences.md#top) en una relación **padre → hijo**: los
valores del hijo se calculan **solo en las filas donde el padre tomó cierto valor**, y
cualquier porcentaje dentro del hijo se mide contra el tamaño de ese **subconjunto
filtrado**, no contra el `count` completo.

Eso es lo que permite modelar distribuciones dependientes reales — «nombres masculinos
solo para hombres», «el diagnóstico depende del sexo», «los niños no tienen cónyuge» —
en una sola descripción declarativa.

> [!NOTE]
> Las salidas de ejemplo que siguen son ilustrativas. Los _valores_ exactos que emite un
> generador pueden cambiar entre versiones del core y entre semillas; lo que la
> característica garantiza son los **conteos** y las **reglas estructurales** (qué filas
> se llenan y cuáles quedan vacías).

![](../../img/guides/parent-child.svg)

*40 filas reales. El padre toma A o B; cada valor del padre tiene su propio alfabeto de hijos, y ninguna fila los mezcla.*

- **drawn** — filas donde el padre eligió A — el hijo de abajo siempre es 1, 2 o 3
- **alt** — filas donde el padre eligió B — el hijo de abajo siempre es 7 u 8

## El problema: los campos independientes producen pares imposibles

Para ver por qué importa [`parent`](../reference/attributes.md#top), conviene mirar qué
pasa **sin** él. Dos secuencias [`text`](../generators/text.md#top), país y ciudad,
declaradas de forma independiente:

```xml
<env count="8" seed="demo">
    <sequence name="Country"><gen type="text" value="Russia,France" percent="50,50"/></sequence>
    <sequence name="City"><gen type="text" value="Moscow,Paris" percent="50,50"/></sequence>
</env>
<block><line><data>${{Country}}: ${{City}}</data></line></block>
```

`tdcv2 demo.tdc`

```
Russia: Moscow
France: Moscow
Russia: Paris
France: Paris
France: Moscow
Russia: Paris
Russia: Moscow
France: Paris
```

Cada campo tira su propio dado. Las filas 2, 3, 5 y 6 son el problema: **France: Moscow
y Russia: Paris** — Moscú en Francia, París en Rusia. Para una prueba que verifica que
«la ciudad pertenece al país», esos datos son basura, y entre más filas, más pares
imposibles.

## La solución: `parent`

Se le da a cada país su propio generador de ciudades, filtrado con
`parent="Country.Valor"`. Ahora la ciudad se elige **solo** en las filas del país que
corresponde:

```xml
<env count="8" seed="demo">
    <sequence name="Country"><gen type="text" value="Russia,France" percent="50,50"/></sequence>
    <sequence name="CityRU" parent="Country.Russia"><gen type="text" value="Moscow,Kazan"/></sequence>
    <sequence name="CityFR" parent="Country.France"><gen type="text" value="Paris,Lyon"/></sequence>
</env>
<block><line><data>${{Country}}: ${{CityRU}}${{CityFR}}</data></line></block>
```

`tdcv2 demo.tdc`

```
Russia: Moscow
France: Lyon
Russia: Kazan
France: Lyon
France: Lyon
Russia: Moscow
Russia: Kazan
France: Paris
```

La columna `Country` es la misma (mismo [`seed`](../core-concepts/determinism.md#top)),
pero ahora la ciudad siempre es consistente: Rusia recibe únicamente `Moscow`/`Kazan`,
Francia únicamente `Paris`/`Lyon`. Los pares imposibles desaparecieron. En cada fila
está activo exactamente uno de los dos generadores de ciudad y el otro queda vacío, así
que `${{CityRU}}${{CityFR}}` produce una sola ciudad.

## Cómo funciona

1. Se declara el **padre** con una distribución
   ([`text`](../generators/text.md#top) con [`percent`](../generators/text.md#top),
   [`template`](../generators/template.md#top) o cualquier otro tipo).
2. Se declara el **hijo** con
   [`parent="Parent.Value"`](../reference/attributes.md#top).
3. El hijo se materializa **solo en las filas donde `Parent == Value`**. En las demás
   filas su valor queda indefinido — una cadena vacía en la
   [interpolación](../core-concepts/output-formatting.md#top).
4. Cualquier porcentaje dentro del hijo se mide contra el número de filas **activas**,
   es decir, contra el subconjunto filtrado.

> [!NOTE]
> **Se compara el valor que el padre SACÓ**
>
>
> `parent="Parent.Value"` se resuelve antes de que corra la
> [capa de formato](../guides/masks-and-case.md#top), así que compara contra el valor que
> produjo el generador del padre, no contra el que imprime la fila. Un padre escrito
> `<gen type="text" value="alpha,beta" case="upper"/>` imprime `ALPHA`, y el hijo que lo
> sigue debe decir igualmente `parent="Kind.alpha"`. La forma impresa no coincide en ninguna
> fila, y TDC lo advierte:
>
> ```text
> warning[TDC216]: "Kind" never produces "ALPHA", so this sequence is drawn on no row
> help: did you mean "alpha"?
> note: "Kind" draws: alpha, beta. parent= compares the value drawn, before case= or mask= changes how it prints.
> ```
>
> Lo mismo vale para `mask=`, `missing=` y `anomaly=`: el hijo mira el valor anterior a ellos.
>
> La excepción es una columna de un grupo [`<uniq>` o `<distinct>`](../constructs/unique-values.md#top)
> a nivel de `<env>`. El grupo puede reemplazar el valor sacado, así que un hijo declarado debajo
> del grupo sigue el valor que el grupo dejó en la fila.
>
> Dentro de [`<pool per="Day">`](../pools/per-group.md#top) rige la misma excepción: una sola tabla
> sirve a todas las filas que imprimen el mismo día, así que `parent="Day.…"` mira el valor
> impreso.
>

## Nombres según el género

El caso clásico: los hombres necesitan nombres masculinos y las mujeres, nombres
femeninos. Un único generador de nombres compartido no puede hacerlo — no conoce el
género de la fila. Dos generadores de nombres, cada uno bajo su propio `parent`, sí:

```xml
<env count="8" seed="users">
    <sequence name="Gender"><gen type="text" value="Hombre,Mujer" percent="60,40"/></sequence>
    <sequence name="MaleName" parent="Gender.Hombre"><gen type="template" value="person.male.firstName"/></sequence>
    <sequence name="FemaleName" parent="Gender.Mujer"><gen type="template" value="person.female.firstName"/></sequence>
</env>
<block><line><data>${{Gender}}: ${{MaleName}}${{FemaleName}}</data></line></block>
```

`tdcv2 demo.tdc`

```
Mujer: Therese
Mujer: Tanya
Hombre: Louis
Hombre: William
Hombre: Wyatt
Hombre: Zachary
Mujer: Betty
Hombre: Joseph
```

- `Gender` con `count="8"` produce 5 `Hombre` + 3 `Mujer`. Un reparto 60/40 es
  exacto en cada 10 filas, 6 + 4, y ocho filas son una parte de esa decena — vea
  [`percent`](../core-concepts/determinism.md#top).
- `MaleName` se llena **solo** en las filas masculinas (la plantilla
  `person.male.firstName` toma valores del diccionario masculino); en las filas
  femeninas queda vacío.
- `FemaleName`, de forma simétrica, se llena solo en las filas femeninas.
- Concatenar `${{MaleName}}${{FemaleName}}` deja exactamente un nombre por fila, y
  siempre corresponde al género — nunca `Hombre: Patricia`.

## Probabilidad dentro de un subconjunto

«30 % de los aficionados» — ¿30 % **de quiénes**? Si solo los rusos pueden ser
aficionados y usted cuenta el 30 % de todo el mundo, la proporción real de aficionados
rusos se reduce a la mitad. Ponga el [`percent`](../generators/text.md#top) en el hijo y se
aplicará a las filas filtradas:

```xml
<env count="200" seed="demo">
    <sequence name="Country"><gen type="text" value="RU,US" percent="50,50"/></sequence>
    <sequence name="FootballFan" parent="Country.RU"><gen type="text" value="Yes,No" percent="30,70"/></sequence>
</env>
<block><line><data>${{Country}} -> [${{FootballFan}}]</data></line></block>
```

`tdcv2 demo.tdc  (first 10 rows)`

```
RU -> [No]
US -> []
RU -> [No]
US -> []
US -> []
RU -> [No]
RU -> [No]
US -> []
RU -> [Yes]
US -> []
```

<!-- doc-check: 200 rows, 30 lines match /Yes/ -->
<!-- doc-check: 200 rows, 70 lines match /No/ -->
<!-- doc-check: 100 rows, 15 lines match /Yes/ -->
<!-- doc-check: 100 rows, 35 lines match /No/ -->

En las filas US, `FootballFan` queda vacío — el generador nunca se dispara ahí.
Contando las 200 filas, columna por columna:

| Qué                                  | Resultado          |
| :----------------------------------- | :----------------- |
| `Country`                            | 100 RU + 100 US    |
| `FootballFan` entre las filas **RU** | 30 `Yes` + 70 `No` |
| `FootballFan` entre las filas **US** | 100 vacías         |

El reparto 30/70 se midió contra las **100** filas RU — «el 30 % de los rusos son
aficionados», no «el 30 % de las 200 filas» (lo cual daría 60 `Yes`). El reparto es
exacto en cada 10 filas RU, así que se mantiene también en una ejecución corta: con
`count="100"` hay 50 filas RU, y son exactamente 15 `Yes` + 35 `No`.

### Variación — otro reparto, el mismo subconjunto

No se cambia nada salvo la máscara del hijo, que pasa a `percent="50,50"`:

```xml
<sequence name="FootballFan" parent="Country.RU"><gen type="text" value="Yes,No" percent="50,50"/></sequence>
```

`tdcv2 demo.tdc  (counts over 200 rows)`

```
FootballFan entre las filas RU:  50 Yes + 50 No
FootballFan entre las filas US:  100 vacías
```

Ahora se obtienen exactamente **50 `Yes` + 50 `No`** entre esas mismas 100 filas RU — la
mitad del subconjunto, no la mitad de `count`. Las filas US siguen vacías. Por eso el
porcentaje vive en el hijo: siempre se escala al segmento filtrado por el padre.

## Orden de declaración

Un padre **debe** declararse antes que su hijo en el documento. Si se declaran al revés,
el render falla de inmediato:

```xml
<env count="8" seed="demo">
    <sequence name="City" parent="Country.Russia"><gen type="text" value="Moscow,Kazan"/></sequence>
    <sequence name="Country"><gen type="text" value="Russia,France" percent="50,50"/></sequence>
</env>
```

`tdcv2 demo.tdc`

```
error[TDC035]: parent sequence "Country" is not declared before this sequence
 --> demo.tdc:3:35
  |
3 |     <sequence name="City" parent="Country.Russia">…
  |                                   ^^^^^^^^^^^^^^
  |
note: Parent sequences must be declared earlier in the same <env>. Forward references and cycles are not supported.
```

El error indica la línea y la columna del problema. No se admiten dependencias cíclicas
ni referencias hacia adelante — el grafo de dependencias se resuelve de arriba hacia
abajo, así que los padres siempre van primero.

## `parent` sin valor

`parent="Parent"` — **sin punto ni valor** — significa «cualquier fila donde el padre
tenga algún valor», sin importar _cuál_. Rara vez se necesita en el primer nivel (un
padre de nivel superior siempre tiene valor), pero es la herramienta para cadenas más
profundas, donde una secuencia intermedia está a su vez filtrada y usted quiere un nieto
solo donde ese nivel intermedio se disparó.

Aquí `Country` elige las filas US, `USCity` llena solo esas filas, y `USZip` debe
aparecer dondequiera que **haya** una ciudad de EE. UU. — cualquiera de ellas —, así que
usa la forma sin valor:

```xml
<env count="8" seed="demo">
    <sequence name="Country"><gen type="text" value="US,UK" percent="50,50"/></sequence>
    <sequence name="USCity" parent="Country.US"><gen type="text" value="New York,Chicago"/></sequence>
    <sequence name="USZip" parent="USCity"><gen type="regex" value="[0-9]{5}"/></sequence>
</env>
<block><line><data>${{Country}} | ${{USCity}} ${{USZip}}</data></line></block>
```

`tdcv2 demo.tdc`

```
US | New York 78249
UK |
US | New York 57932
UK |
UK |
US | Chicago 53976
US | New York 41341
UK |
```

`USZip` se dispara en cada fila US y en ninguna otra — `parent="USCity.New York"` lo
habría restringido únicamente a Nueva York. La forma sin valor dice «hereda el filtro
del padre, no agregues el mío», que es justo lo que se quiere para un campo que cuelga
de lo que sea que haya producido el padre.

> [!CAUTION]
> **`missing=` en el padre no detiene al hijo**
>
>
> «Cualquier fila donde el padre tenga un valor» se lee como **cualquier fila que dejó
> pasar el filtro propio del padre**, no como «cualquier fila donde el padre salió no
> vacío». Un padre que vacía parte de sus filas con
> [`missing=`](../guides/anomalies.md#top) sigue contando esas filas como suyas, y el hijo
> las llena:
>
> ```
> P=[]  C=[child]
> P=[b] C=[child]
> P=[]  C=[child]
> ```
>
> Si el hijo debe desaparecer junto con los vacíos, dígalo con una condición —
> `if="P !== ''"` es verdadero exactamente cuando `P` produjo algo — en vez de confiar en el
> `parent=` sin valor. Un simple `if="P"` es otra prueba: también es falso donde `P` contiene la
> palabra `false`.
>

## Interacción con `if`

Las [expresiones `if`](../reference/attributes.md#top) se evalúan contra los valores de la
fila actual. En una fila filtrada, el valor del hijo queda indefinido — se trata como
vacío, es decir, como falso. Así que una condición sobre una columna hija excluye
automáticamente las filas donde ese hijo nunca se disparó, sin ninguna verificación
explícita del padre:

```xml
<env count="10" seed="demo">
    <sequence name="Country"><gen type="text" value="RU,US" percent="50,50"/></sequence>
    <sequence name="FootballFan" parent="Country.RU"><gen type="text" value="Yes,No" percent="30,70"/></sequence>
</env>
<block><line>
    <data>${{Country}} ${{FootballFan}}</data>
    <data if="FootballFan == Yes"> BUY</data>
</line></block>
```

`tdcv2 demo.tdc`

```
RU No
US
RU No
US
US
RU No
RU No
US
RU Yes BUY
US
```

La marca ` BUY` se imprime solo donde `FootballFan == Yes`. Las filas US tienen un
`FootballFan` vacío, que la comparación lee como falso, así que salen sin ella — y nunca hizo
falta escribir `Country == RU` en la condición.

### Una secuencia con ramas `if=` bajo un padre

`parent=` y las [ramas `if=`](../core-concepts/sequences.md#una-secuencia-condicional) trabajan
juntos: el padre decide qué filas tienen valor y las ramas, cuál. Una fila fuera de las filas del
padre no toma ninguna rama, ni siquiera la que no tiene condición:

```xml
<env count="6" seed="demo">
    <sequence name="Country"><gen type="text" value="RU,US" percent="50,50"/></sequence>
    <sequence name="Region" parent="Country.RU">
        <gen if="_count % 2 == 0" type="text" value="North"/>
        <gen type="text" value="South"/>
    </sequence>
</env>
<block><line><data>${{Country}} ${{Region}}</data></line></block>
```

`tdcv2 demo.tdc`

```
RU South
US
RU South
US
US
RU North
```

## Un árbol en los datos, no en la configuración

`parent` relaciona una **secuencia** con otra. Casi con la misma frecuencia aparece otra
tarea: un registro que apunta a _otro registro del mismo tipo_. Un empleado cuyo jefe es
un empleado, un comentario que responde a un comentario, una categoría dentro de una
categoría.

Eso es una columna, no una construcción, y toda la dificultad está en una palabra:
**ciclos**. Una cadena de jefes que se cierra sobre sí misma colgará a lo que intente
dibujarla, y volver a sortear no lo arregla, porque el problema está en la forma y no en
ningún valor concreto.

La solución es aritmética y no necesita nada nuevo. Que cada registro apunte a un **id
menor que el suyo**:

```xml
<env count="10" seed="tree" local="en">
    <sequence name="Id"><gen type="increment" value="1"/></sequence>
    <sequence name="Back"><gen type="number" value="1..4"/></sequence>
    <sequence name="ParentId"><compute><result>
        <choose>
            <when>
                <test><less_than><subtract><to_number><field name="Id"/></to_number><to_number><field name="Back"/></to_number></subtract><int v="1"/></less_than></test>
                <then>
                    <choose>
                        <when><test><equals><to_number><field name="Id"/></to_number><int v="1"/></equals></test><then><int v="0"/></then></when>
                        <otherwise><int v="1"/></otherwise>
                    </choose>
                </then>
            </when>
            <otherwise><subtract><to_number><field name="Id"/></to_number><to_number><field name="Back"/></to_number></subtract></otherwise>
        </choose>
    </result></compute></sequence>
    <sequence name="Author"><gen type="template" value="person.lastName"/></sequence>
</env>
<block>
    <line><data>${{Id}},${{ParentId}},${{Author}}</data></line>
</block>
```

`tdcv2 tree.tdc`

```
1,0,Thomas
2,1,Castro
3,1,Martinez
4,1,Patrick
5,3,Arnold
6,5,Enriquez
7,5,Ramirez
8,7,Wood
9,7,Bowers
10,7,Franklin
```

Se lee como `id, parent_id, autor`. `Back` es cuántas filas hacia arriba se engancha este
registro — de una a cuatro — y las dos ramas de `<choose>` resuelven el principio del
archivo: el registro 1 recibe `0`, la raíz, y todo lo que llegaría más arriba se engancha
a la raíz.

Lo que eso garantiza por construcción, no por suerte:

- **Sin ciclos.** Toda flecha apunta a un número menor, así que seguirlas siempre termina.
- **Una sola raíz.** Solo el registro 1 no tiene padre.
- **Una forma viva.** El registro 1 tiene aquí tres hijos y el 2 ninguno, porque `Back` se
  sortea por fila. Amplíelo a `1..20` para un árbol plano y ancho; redúzcalo a `1..2` para
  uno profundo y estrecho.

La misma columna sirve para un organigrama, un árbol de comentarios, una lista de
materiales o categorías anidadas. Lo que los registros _dicen_ es otra cuestión: el texto
de un comentario es simplemente [`text.paragraph`](../generators/template.md#top) y no tiene
que formar una conversación coherente para que el árbol sea un árbol válido.

## Véase también

- **[Secuencias](../core-concepts/sequences.md#top)** y
  [`parent`](../reference/attributes.md#top) — la mecánica detrás del filtro.
- **[Determinismo y proporciones](../core-concepts/determinism.md#top)** — cómo
  [`seed`](../core-concepts/determinism.md#top) vuelve reproducible una ejecución, y dónde
  [`percent`](../core-concepts/determinism.md#top) es exacto.
- **[Datos coherentes y relacionales](coherent-data.md#top)** — padre → hijo mediante
  búsqueda por nombre.

---

← Anterior: [Un pack leído línea por línea](../compute/walkthrough.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Datos coherentes y relacionales](./coherent-data.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/guides/hierarchical-dependencies)**
