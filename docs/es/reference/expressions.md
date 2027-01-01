<a name="top"></a>

[English](../../reference/expressions.md#top) · [Русский](../../ru/reference/expressions.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/reference/expressions)**

← Anterior: [Códigos de error](./errors.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Comparación y verdad](./comparison.md#top) →

---

# Expresiones

Un pequeño lenguaje que se lee igual en todos los lugares donde se usa:

| Dónde                      | Qué responde                                                                     |
| :------------------------- | :-------------------------------------------------------------------------------- |
| `if=`                      | si un `<gen>`, un `<data>`, una `<line>` o un `<group>` participa en esta fila    |
| `filter=`                  | de qué miembros de un [pool](../pools/filter.md#top) puede sortear esta fila         |
| `missing_when=`            | en qué filas un valor [puede faltar](../guides/missing-data.md#top)                  |
| `renew=`                   | en qué filas un [pool](../pools/per-group.md#top) se construye de nuevo              |
| `that=` y `each=` de un `<assert>` | si se cumple una [comprobación de los datos](../constructs/self-checking.md#top) |
| `expr=`                    | el VALOR de una columna [`formula`](../generators/formula.md#top)                    |
| un parámetro de distribución | el valor de `mean`, `sd`, `lambda` … [en esta fila](../guides/statistical-distributions.md#un-parámetro-puede-seguir-a-otra-columna) |

Los dos últimos conservan el valor que da la expresión; todos los demás lo leen como un sí o un
no. Mismos operadores, mismas funciones, mismos nombres para las mismas columnas —
que es lo que impide que una condición y una columna calculada acaben significando cosas
distintas con las mismas palabras.

```xml
<sequence name="Zone">
  <gen if="Country in [US, CA, MX]" type="text" value="NAFTA"/>
  <gen if="Country in [FR, DE]"     type="text" value="EU"/>
  <gen                              type="text" value="ROW"/>
</sequence>
<sequence name="Handling">
  <gen if="Weight > 20"      type="text" value="freight"/>
  <gen if="_count % 2 == 0"  type="text" value="courier-even"/>
  <gen                       type="text" value="parcel"/>
</sequence>
```

`tdcv2 shipping.tdc`

```
US NAFTA 2kg parcel
FR EU 14kg courier-even
CA NAFTA 7kg parcel
DE EU 30kg freight
MX NAFTA 5kg parcel
JP ROW 22kg freight
```

El último `<gen>` de cada secuencia no lleva `if=`, así que recoge todo lo que las
condiciones de arriba dejaron pasar — la misma forma que un `else`.

## Valores

| Usted escribe     | Qué significa                                                              |
| :---------------- | :-------------------------------------------------------------------------- |
| `Country`         | el valor que esa secuencia produjo en esta fila                             |
| `Person.Email`    | un campo de una [secuencia compuesta](../core-concepts/sequences.md#top)       |
| `Gender.Male`     | «¿Gender es Male ahora mismo?» — se lee como `parent="Gender.Male"`          |
| `Male`            | una **palabra desnuda**: un nombre que no es secuencia es su propio texto    |
| `42`, `1.5`       | un número                                                                   |
| `'texto'`         | una cadena entre comillas, cuando el texto lleva espacios o parece un nombre |
| `_count`, `_last` | un [integrado](builtins.md#top) — el número de fila, la marca de última fila    |

Dentro de las comillas `\t` es un tabulador, `\n` un salto de línea y `\'` la propia comilla, así
que `count(split(Row, '\t'))` cuenta las celdas de una línea separada por tabuladores.

Un número se escribe con las cifras del 0 al 9: `42`, `1.5`, `.5`, `-2`, `+2`, `1e6`. `0x1F` no
lo es, ni en una expresión ni en ningún atributo que tome un número. Un nombre puede llevar letras
de cualquier escritura, cifras, `_` y `$`, y no puede empezar por una cifra. Los valores de una
lista y de una función van separados por comas, una entre cada dos: `['US' 'CA']` y `max(1 2)` se
rechazan (`TDC100`, y `TDC294` en `expr=`).

La palabra desnuda es lo que permite escribir `Gender == Male` sin comillas. También
significa que **una errata se compara como palabra y no coincide con nada**, así que `check`
busca erratas:

- Un nombre desconocido a la izquierda (`Gendr == Male`) o un campo desconocido
  (`Person.Emial`) es un error, [TDC215](errors.md#top).
- Una palabra que la columna nunca produce (`Gender == Mal`, `Gender.Mal`) es una advertencia,
  [TDC216](errors.md#top), y la corrida sigue con una rama que ninguna fila toma.
- En una columna que sale de un pack o de un archivo, el config no enumera los valores, así que
  una palabra mal escrita no se notifica.
- Una palabra a una errata del nombre de una columna (`Pirce` junto a una columna `Price`) es una
  advertencia, [TDC330](errors.md#top). Si se quiere la palabra misma, va entre comillas: `'Pirce'`.
- Una palabra que es el nombre de una columna es esa columna. En un `if=` o un `missing_when=` que
  decide un valor, la columna tiene que estar declarada más arriba; si no, es un error,
  [TDC308](errors.md#top). Entre comillas es la palabra: `Tier == 'Gold'` junto a una columna `Gold`.

## Números enteros

Un double guarda todos los enteros hasta 2⁵³ y a partir de ahí empieza a saltárselos, así que una
expresión construida solo sobre doubles responde así:

`lo que un double dice de dos números distintos`

```
9007199254740993 == 9007199254740992   true
9007199254740993 -  9007199254740992   0
```

Las dos cosas son falsas, y falsas en silencio — que para un generador de datos es la peor forma
de estar equivocado: la ejecución termina y el archivo parece correcto. Por eso un operando que
ES un número entero se lleva como tal, y solo pasa a double cuando algo se lo pide:

| | |
| :--- | :--- |
| un literal sin punto ni exponente | sigue siendo entero |
| una columna cuyo valor se lee como dígitos | compara como entero contra otro entero |
| `+ - * %` sobre dos enteros | siguen siendo enteros |
| `abs` `round` `floor` `ceil` `trunc` sobre un entero | siguen siendo enteros: redondear un entero es ese mismo entero, del tamaño que sea |
| `min` `max` `sum` mientras todos los argumentos sean enteros | siguen siendo enteros |
| `/` | **siempre** en coma flotante — la división no es cerrada sobre los enteros |
| lo que se pasa a `sqrt`, `log`, `sin`… | pasa a double: esas no tienen respuesta exacta que dar |

El dominio son 64 bits con signo, el mismo que la [capa compute](compute.md#top): el entero más
ancho que las cinco implementaciones manejan de forma nativa. Un RESULTADO aritmético más allá
es un rechazo, con las mismas palabras que usa compute, en vez de un deslizamiento silencioso de
vuelta a la coma flotante:

`tdcv2 ledger.tdc`

```
tdcv2: integer overflow: 9223372036854775808 is outside the signed 64-bit range
```

El rechazo viene de la corrida, no de `check`: ambos operandos están dentro del dominio y solo
la respuesta queda fuera, así que no hay nada que el validador pueda probar.

Un LITERAL más ancho que el dominio es otra cosa: es un double. `1 / 0 >
100000000000000000000` es la manera de escribir «mayor que cualquier entero que sostenemos», y
funciona; el precio es que dos literales que redondean al mismo double se comparan iguales, así
que `10000000000000000000 == 10000000000000000001` es **verdadero**. Si quería un identificador
y no un número, escríbalo como texto.

Un borde que conviene saber: −2⁶³ se alcanza con aritmética pero no se escribe como literal,
porque `-9223372036854775808` es un signo menos aplicado a una magnitud que supera en uno al mayor
positivo.

## Fracciones

Los números de hasta quince dígitos se calculan tal como están escritos: `0.1 + 0.2` es `0.3`, y
`100 * 1.1 > 110` es falso. Vale para `+ - * / %`, para las comparaciones, para `pow` con exponente
entero y para `sum`, `mean`, `median` y `stddev`. Un número con más dígitos, como `1 / 3` o `sqrt(2)`,
es un doble de unos dieciséis dígitos, y también lo es lo que se calcula con él.

Una fracción se imprime con los dígitos más cortos que se leen de vuelta como el mismo número. El
exponente aparece solo desde `1e+21` y por debajo de `1e-6`. `decimals=` en la
[fórmula](../generators/formula.md#top) redondea el número que se imprimiría, la mitad alejándose de cero:
`56.025` pasa a ser `56.03`.

Una columna de texto entra en la aritmética cuando su texto es un número: `42`, `.5`, `1e3`, `0x10`. Un
texto como `1,5` o `1 000` no lo es.

## Operadores

| Grupo          | Operadores                       |
| :------------- | :------------------------------- |
| comparación    | `== != === !== < > <= >=`        |
| lógica         | `&& \|\| !`                      |
| aritmética     | `+ - * / %`                      |
| pertenencia    | `in`                             |
| elección       | `a ? b : c`                      |

`&&` y `||` se detienen en cuanto se conoce la respuesta: si a la izquierda de `&&` hay un
falso, o a la izquierda de `||` un verdadero, la parte derecha no se calcula. Por eso
`N > 0 && 10 % N == 0` es seguro en una fila donde `N` es 0.

`+` **suma** siempre que ambos lados se lean como números, y toda columna se lee como
texto, así que `Price + Delivery` sobre dos columnas decimales es aritmética y no una
cadena unida. Solo concatena cuando un lado realmente no es un número: `'a' + 'b'` da
`ab`. Para unir valores a propósito, póngalos juntos donde se imprimen:
`${{First}} ${{Last}}`.

`==` pregunta si ambos lados son el mismo **número**; `===`, si se imprimen con los mismos
**caracteres**. Cada columna es texto, así que las dos preguntas son de verdad distintas —
vea [Comparación y verdad](comparison.md#top), que además fija qué cuenta como verdadero para un
`if="Flag"` a secas.

> [!CAUTION]
> **`%` es euclidiano, y eso no es lo que hace su lenguaje**
>
> `-3 % 2` es **1** aquí. JavaScript, Java, C# y Rust responden −1; Python responde 1.
>
> Un DIVISOR negativo es donde Python también se separa: `7 % -3` es **1** aquí y −2 allí.
> El resultado nunca lleva signo — siempre está en `0 … |divisor| - 1`.
>
> La razón no es de gusto. La [capa compute](compute.md#top) ya tenía `<mod>` y ya respondía 1, así
> que un `%` que tomara prestada la convención del anfitrión haría que un mismo motor diera dos
> respuestas distintas a la misma pregunta según a qué capa acudiera usted.

`in` toma una lista a su derecha. Un solo valor entre comillas o una columna en ese lugar
funciona como `==`. Una lista `[…]` en cualquier otro sitio lanza [TDC259](errors.md#top). La comparación de dentro es tan laxa como la de `==`, así que una
columna de texto contra una lista de palabras numéricas sigue coincidiendo.

```xml
<gen if="Country in [US, CA, MX]" .../>   <!-- en vez de tres == unidos por || -->
```

Una expresión puede ser tan larga como haga falta: una suma, una fila de `||` y una escalera de
`A ? 1 : B ? 2 : 3` no tienen límite en el número de sus partes. El anidamiento sí lo tiene, 32
niveles, y más allá `check` responde con [TDC100](errors.md#top). Un nivel es un paréntesis o
corchete, el centro de `A ? … : B` y cada signo después del primero cuando van seguidos, como en
`!!A`.

## Funciones

| Función                    | Toma       | Da                                                 |
| :------------------------- | :--------- | :------------------------------------------------- |
| `abs(x)`                   | 1          | magnitud                                           |
| `ceil(x)` `floor(x)`       | 1          | arriba / abajo al entero                           |
| `trunc(x)`                 | 1          | hacia cero — `trunc(-7.5)` es −7, `floor` da −8    |
| `round(x)`                 | 1          | el más cercano, la mitad **alejándose del cero**   |
| `min(…)` `max(…)`          | 1 o más    | el menor / el mayor                                |
| `len(s)`                   | 1          | cuántos caracteres                                 |
| `is_empty(s)`              | 1          | si el texto está vacío; preguntado sobre una columna, [no vacía la fórmula](../generators/formula.md#top) |
| `starts_with(s, p)`        | 2          | prueba de prefijo                                  |
| `ends_with(s, p)`          | 2          | prueba de sufijo                                   |
| `contains(s, p)`           | 2          | prueba de subcadena                                |
| `lower(s)` `upper(s)`      | 1          | mayúsculas y minúsculas                            |
| `split(s, sep)`            | 2          | texto cortado en lista — ver [Listas dentro de una fila](#listas-dentro-de-una-fila) |
| `join(list, sep)`          | 2          | una lista de vuelta a texto                        |
| `count(list)`              | 1          | cuántos elementos                                  |
| `at(list, i)`              | 2          | el elemento i, contando **desde cero**             |
| `sum(list)`                | 1          | el total — sigue entero mientras todos lo sean     |
| `mean(list)` `median(list)`| 1          | media y valor central                              |
| `stddev(list)`             | 1          | desviación típica **poblacional**, dividida por n  |
| `sqrt(x)`                  | 1          | raíz cuadrada                                      |
| `pow(x, y)`                | 2          | x elevado a y                                      |
| `exp(x)`                   | 1          | e elevado a x                                      |
| `log(x)` `log10(x)`        | 1          | logaritmo natural / decimal                        |
| `sin(x)` `cos(x)` `tan(x)` | 1          | funciones circulares, en **radianes**              |
| `asin(x)` `acos(x)` `atan(x)` | 1       | sus inversas, en radianes                          |
| `atan2(y, x)`              | 2          | el ángulo del punto (x, y), sobre (−π, π]          |
| `sinh(x)` `cosh(x)` `tanh(x)` | 1       | funciones hiperbólicas                             |
| `cbrt(x)`                  | 1          | raíz cúbica — también de negativos, a diferencia de `pow` |
| `expm1(x)` `log1p(x)`      | 1          | eˣ−1 y log(1+x), exactas cerca de cero             |
| `log2(x)`                  | 1          | logaritmo binario — exacto en una potencia de dos  |
| `asinh(x)` `acosh(x)` `atanh(x)` | 1     | funciones hiperbólicas inversas                    |
| `hypot(x, y)`              | 2          | longitud del vector, sin desbordar por el camino   |
| `hash(n, salt)`            | 2      | valor repetible en [0, 1) a partir de dos números |
| `noise(t, scale, salt)`    | 3      | deriva suave: un valor nuevo cada `scale` filas, suavizado |
| `gauss(x, c, w)`           | 3      | campana centrada en c: `exp(-((x - c) / w)²)`    |
| `clamp(x, lo, hi)`         | 3      | x contenido en [lo, hi]; con lo > hi gana el techo |
| `lerp(a, b, t)`            | 3      | fracción t del camino de a a b; exacto en ambos extremos, extrapola fuera |
| `sign(x)`                  | 1          | −1, 0 o 1                                          |
| `erf(x)` `erfc(x)`         | 1          | la función de error y su complemento               |
| `gamma(x)` `lgamma(x)`     | 1          | Γ(x), y log \|Γ(x)\| para cuando Γ desborda        |
| `beta(a, b)`               | 2          | Γ(a)Γ(b)/Γ(a+b)                                    |
| `digamma(x)`               | 1          | ψ(x), la derivada de log Γ                         |
| `zeta(s)`                  | 1          | la función zeta de Riemann, para s real            |
| `degrees(x)` `radians(x)`  | 1          | entre las dos formas de escribir un ángulo         |
| `prev(Column, initial)`    | 2          | esa columna una fila atrás — requiere `mode="sequential"`, véase abajo |

Los operadores — comparaciones, conectivas lógicas y aritmética — dan el doble más cercano a la
respuesta exacta, así que las cinco implementaciones no pueden discrepar sobre ellos. Las FUNCIONES de la tabla de arriba son las que TDC calcula por sí
mismo, y por eso cada una lleva una cota de precisión en vez de una promesa de exactitud.

> [!NOTE]
> **Dos reglas que conviene saber antes de apoyarse en ellas**
>
> **`round` manda la mitad alejándose del cero.** `round(0.5)` es 1 y `round(-0.5)` es −1.
> JavaScript redondea la mitad hacia +∞, Python al par, Java hacia arriba: tres anfitriones,
> tres respuestas, ninguna simétrica. TDC declara la suya para que una columna de negativos se
> comporte como una de positivos.
>
> **`len` cuenta puntos de código.** `len("😀")` es 1, no los 2 que daría UTF-16 — pero un
> emoji de familia hecho de varios puntos de código cuenta como varios. Los grupos de grafemas
> serían la respuesta humana y necesitan una tabla de segmentación Unicode que no toda
> implementación puede llevar, así que gana la unidad portable. `len("10")` es 2: una función
> de cadena lee su argumento como texto, nunca como número.

## Azar repetible, y formas donde ponerlo

Cinco de las funciones de la tabla anterior existen para un solo trabajo: construir un
valor que VARÍE como varían los datos reales, sin sortear nada. Cada una es un cálculo
corriente sobre sus argumentos, así que los mismos argumentos dan siempre la misma
respuesta, en las cinco implementaciones.

### `hash(n, salt)` — un valor repetible en [0, 1) a partir de dos números

La que se busca cuando cada fila quiere su propio coeficiente:

```xml
<tdc><env count="5" seed="w">
  <sequence name="N"><gen type="increment" value="1"/></sequence>
  <sequence name="Amp"><gen type="formula" decimals="4"
       expr="1.4 * (0.94 + 0.12 * hash(N, 12.9))"/></sequence>
</env><block><line><data>${{N}},${{Amp}}</data></line></block></tdc>
```

```
1,1.3862
2,1.4128
3,1.4559
4,1.4518
5,1.4734
```

`salt` es lo que diferencia dos columnas de una misma fila: `hash(N, 1)` y `hash(N, 2)`
son secuencias sin relación, de modo que una fila puede llevar varios coeficientes
independientes sin una segunda semilla.

Sustituye al truco de los shaders — `sin(n * 12.9898) * 43758.5453`, menos su parte
entera — al que se recurre habitualmente. AQUÍ ese truco es seguro, porque TDC calcula su
propio `sin` y las cinco implementaciones coinciden hasta el último bit. Lo que cuesta son
dos llamadas trascendentes por fila, calculadas por software, y una línea que nadie puede
leer. `hash` es aritmética entera y dice lo que es.

### `noise(t, scale, salt)` — deriva suave

Un valor nuevo cada `scale` filas, suavizado entre ellos. Así es como se comporta de
verdad una línea de base errante, y tres senos modulados no saben hacerlo: medido sobre
4.096 muestras, los senos ponen el 74,6 por ciento de su potencia en tres bandas de
frecuencia donde esto pone el 51,5.

```xml
<sequence name="Drift"><gen type="formula" expr="0.3 * (noise(_count, 300, 7) - 0.5)"/></sequence>
```

Dos propiedades en las que se puede confiar, ambas exactas y no aproximadas:

- **En un punto de la retícula el valor ES `hash` ahí.** `noise(k * scale, scale, salt)`
  es igual a `hash(k, salt)` — los mismos bits, no «con precisión de un ulp» — porque el
  suavizado interpola con `a * (1 - u) + b * u`. El borde de una celda es, por tanto,
  continuo.
- **El punto medio de una celda es la media simple de sus extremos.**

Un `scale` de cero divide por cero y da NaN, la misma respuesta que da aquí `sqrt(-1)`. En
una columna eso no se imprime: se rechaza por su nombre, porque un archivo lleno de `NaN`
sin haber avisado a nadie es peor que una ejecución que se detiene.

### `gauss(x, c, w)` — una campana centrada en `c`

`exp(-((x - c) / w)²)`: uno en el centro, decayendo a ambos lados, y `w` fija el ancho.

```xml
<tdc><env count="7" seed="w">
  <sequence name="X"><gen type="increment" value="1"/></sequence>
  <sequence name="G"><gen type="formula" decimals="4" expr="gauss(X, 4, 1.5)"/></sequence>
</env><block><line><data>${{X}},${{G}}</data></line></block></tdc>
```

```
1,0.0183
2,0.1690
3,0.6412
4,1.0000
5,0.6412
6,0.1690
7,0.0183
```

No es una densidad de probabilidad: no está escalada para integrar uno. Es la FORMA, para
multiplicar otra cosa por ella.

### `clamp(x, lo, hi)` — mantener un valor dentro de un rango

La barrera de todo lo que se acumula. **Si `lo` es mayor que `hi`, gana el techo**:
`clamp(x, 9, 2)` es 2 para cualquier `x`. El orden importa y se declara en vez de dejarlo
a la comparación que cada implementación haga primero: la referencia y sus cuatro puertos
discreparon una vez sobre esto, y lo atrapó una prueba compartida.

### `lerp(a, b, t)` — la fracción `t` del camino de `a` a `b`

**Exacta en ambos extremos**: `lerp(10, 20, 0)` es exactamente 10 y `lerp(10, 20, 1)` es
exactamente 20. Por eso existe en vez de escribirse a mano: la forma natural
`a + (b - a) * t` falla `b` en `t = 1` en el 41 por ciento de 200.000 pares aleatorios,
porque la resta pierde bits bajos que la suma no puede devolver. Aquí se calcula
`a * (1 - t) + b * t`, que no puede perderlos.

Fuera de [0, 1] extrapola en lugar de rechazar — `lerp(10, 20, 2)` es 30 — porque un valor
que se pasó de rango suele ser la aritmética de quien llama, no un error, y `clamp` está
justo al lado para cuando sí lo es.

## Una columna que lee su propio pasado

Todas las funciones anteriores responden desde UNA fila. `prev(Columna, inicial)` es la
excepción: lee `Columna` de la fila anterior. En la primera fila, y después de una fila donde
`Columna` salió vacía, entrega `inicial`. Es lo que
necesita un paseo aleatorio — cada fila es la anterior más un paso — y lo que ninguna
expresión podía decir antes.

```xml
<env count="3600" seed="p001" mode="sequential">
  <sequence name="RR">
    <gen type="formula" decimals="3"
         expr="clamp(prev(RR, 700) + (hash(_count, 3) - 0.5) * 180, 350, 1400)"/>
  </sequence>
</env>
```

`prev` toma el NOMBRE de la columna, sin evaluar. Escribir `RR` en cualquier otro lugar de
esa expresión daría el valor de ESTA fila, que es justamente lo que `prev` mira más atrás.

**Requiere `mode="sequential"` en `<env>`, y lo dice si se olvida.** El modo es una promesa:
la fila N se calcula después de la fila N−1. Sin él, el motor puede resolver cualquier fila
sin tocar la anterior — así transmite una ejecución mayor que la memoria — y `prev()` estaría
leyendo una fila que todavía no existe.

> [!CAUTION]
> **`mode="sequential"` y `order="sequential"` no son lo mismo**
>
> `order="sequential"` en un `<gen>` recorre los valores de ese generador en el orden escrito,
> en vez de sortearlos. Trata de los valores de UNA columna.
>
> `mode="sequential"` en `<env>` trata de la EJECUCIÓN entera: las filas se calculan una tras
> otra. Las palabras coinciden; los sujetos no.

Lo que cuesta el modo, y lo que rechaza:

- La ejecución se mantiene en memoria (motor 1) y las optimizaciones por columna quedan
  apagadas. Es el precio honesto de una columna que lee su propio pasado, y solo lo paga
  quien lo pidió.
- `mode="sequential"` junto con `engine="2"` o `engine="3"` se rechaza, nombrando **ambos**
  atributos. Esos motores resuelven cualquier fila sin la anterior — ese es su diseño — así
  que no se pueden cumplir las dos cosas.
- `prev()` dentro de un `if=` también se rechaza (`TDC331`), igual que `prev()` dentro de un
  `filter=`, de un `<assert>` o de un parámetro de distribución: una condición se responde por fila, y el motor que la responde puede
  tomar las filas en cualquier orden. El rechazo lo dice así, en lugar de señalar
  `mode="sequential"`, que en este caso ya está puesto. Calcule el valor anterior en un
  `<gen type="formula">` y pruebe esa columna.

Todo lo demás sigue funcionando al lado: `percent=`, `uniq` y `distinct` no se ven afectados,
porque las columnas se registran en el orden de declaración y ese es el mismo orden del que
depende `prev()`.

## Listas dentro de una fila

Una secuencia con `repeat=` pone varios valores en un campo, unidos por su `separator=`. Al
imprimirse, y al compararse con `==`, el campo es ese texto unido. Las funciones de listas lo leen
como lista: `sum`, `mean`, `median`, `stddev`, `count`, `at`, `join`, `min` y `max`, al recibir
la columna por su nombre, reciben sus elementos. Los campos de un
[pool por fila](../pools/per-row.md#top) se leen igual.

Una lista vacía tiene `count` y `sum` iguales a `0`. No tiene `mean`, `median`, `stddev`, `min` ni `max`:
la celda queda vacía, y una condición sobre ellos es falsa.

Una lista sigue siendo lista venga de donde venga: de un campo de una secuencia compuesta
(`count(P.tags)`), de una rama `if=`, de un `<mix>` o un `<switch>`, de un pool. Y se puede
preguntar por ella en cualquier expresión: `expr=`, `if=`, `filter=`, `missing_when=`, `renew=`,
un `<assert>`, un parámetro de distribución.

```xml
<sequence name="Prices">
  <gen type="number" value="10..200" repeat="3" separator=","/>
</sequence>
<sequence name="Basket">
  <gen if="sum(Prices) > 300" type="text" value="large"/>
  <gen type="text" value="ordinary"/>
</sequence>
```

Una columna puede tener una lista solo en algunas filas. Un valor único es una lista de un
elemento, y una celda vacía es una lista vacía:

```xml
<tdc>
  <env count="4" seed="demo" local="en">
    <sequence name="Kind"><gen type="text" value="retail,bulk"/></sequence>
    <sequence name="Qty">
      <gen if="Kind == 'bulk'" type="number" value="10..90" repeat="2..4" separator=";"/>
      <gen type="number" value="1..9"/>
    </sequence>
    <sequence name="N"><gen type="formula" expr="count(Qty)"/></sequence>
    <sequence name="Sum"><gen type="formula" expr="sum(Qty)"/></sequence>
  </env>
  <block><line><data>${{Kind}} | ${{Qty}} | ${{N}} | ${{Sum}}</data></line></block>
</tdc>
```

`tdcv2 qty.tdc`

```
bulk | 69;87;34;77 | 4 | 267
bulk | 72;89;79 | 3 | 240
retail | 9 | 1 | 9
bulk | 80;62 | 2 | 142
```

Hay una excepción: sobre una columna que nunca contiene una lista, una fórmula sigue
[su propia regla](../generators/formula.md#una-fuente-vacía-da-una-respuesta-vacía), y una celda vacía deja también vacío
`count(N)`. En una condición, `count(N) == 0` es verdadero en esa fila.

Un valor pegado a partir de varias partes es texto, aunque una de las partes sea una lista. Para
contar sus elementos, dé un nombre a esa parte: `count(P.tags)`, no `count(P)`.

Las demás funciones y todos los operadores siguen viendo el texto: `len(Prices)` cuenta sus
caracteres, separadores incluidos. `split` es para un texto que no es una columna de lista,
como `split(Code, '-')`.

`min` y `max` leen listas y valores sueltos en cualquier orden: funcionan `max(Prices)`,
`max(1, 9, 4)` y `max(Prices, 100)`, y una lista cuenta por sus elementos. Si uno de los valores es
texto, como `n/a`, no hay respuesta: una fórmula detiene la ejecución y nombra la columna, y una
condición es falsa. Un separador vacío corta en caracteres sueltos, la misma unidad que cuenta
`len`, así que `count(split(s, ''))` y `len(s)` nunca discrepan.

> [!NOTE]
> **`at` cuenta desde cero y rechaza un índice que no lo es**
>
> `at(list, 0)` es el primer elemento. **Pasado el final el resultado es texto vacío**, y a
> propósito: `repeat="1..4"` hace filas de longitudes distintas, y preguntar por el tercer
> elemento de una fila de dos es una pregunta real con una respuesta vacía. Para preguntar
> antes está `count(list)`.
>
> Todo lo demás se rechaza en vez de responder con esa misma cadena vacía: un índice negativo,
> uno fraccionario, uno que no es un número, y un sujeto que no es una lista:
>
> ```xml
> <gen if="at(Code, 1) > 100" …/>     <!-- rechazado: TDC260 — Code tiene un solo valor -->
> <gen if="at(Prices, 1) > 100" …/>   <!-- Prices es una lista repeat=: su segundo elemento -->
> ```
>
> `Code` tiene un valor por fila, así que la primera línea pide el segundo elemento de algo que no
> tiene elementos. Los errores escritos tal cual los detecta `tdcv2 check` antes de que exista una
> fila; un índice que se calcula sobre la marcha — `at(list, _count - 1)` — se comprueba al
> construir la fila.

## Por qué TDC calcula sus propias funciones trascendentes

IEEE-754 fija para `+ - * /` y `sqrt` exactamente una respuesta legal, así que sobre ellas
todos los lenguajes coinciden. No dice nada sobre `sin`, `cos`, `exp`, `log` ni `pow` — cada
libm elige su propio algoritmo — y la diferencia es medible, no teórica:

| | `tan(1)` |
| :--- | :--- |
| Node | `3ff8eb245cbee3a6` |
| Python | `3ff8eb245cbee3a5` |

De setenta y siete valores muestreados, dieciséis discrepan en al menos dos de las cinco
implementaciones. En un `timeseries` eso no se ve: cada número se redondea a una cadena
decimal antes de convertirse en salida, y el último bit muere de camino. Una comparación no
tiene paso de redondeo, así que ese bit se vuelve otra fila y otro archivo — en una
herramienta cuya promesa entera es que cinco implementaciones producen los mismos bytes.

Por eso TDC las calcula por sí mismo, igual que ya calcula sus propios números aleatorios en
vez de confiar en los de cada lenguaje. Cada una cae dentro de **4 ulp** del valor verdadero, sea
cual sea el tamaño del argumento. Y, mucho más importante, todas caen sobre el **mismo** double en
las cinco. Coincidir con una libm concreta no es el objetivo ni podría serlo: las libms no
coinciden entre sí.

Las cotas se comprueban, no se afirman, sobre una malla de puntos para cada función. Los extremos
de un intervalo son lo que importa: una serie truncada dos términos antes de tiempo es
invisible en mitad de un intervalo y se desvía trece ulp en el borde — que es exactamente el
fallo tras el cual se escribió la comprobación.

La mayoría se acerca más: `gamma`, `beta` y `zeta` quedan dentro de 1 ulp; `pow`, `erf`, `lgamma`
y `digamma`, dentro de 2; `erfc`, dentro de 3. El tamaño de un ángulo tampoco cuesta nada:
`sin(1000000000)` es tan preciso como `sin(1)`.

```xml
<sequence name="Month"><gen type="increment" value="1"/></sequence>
<sequence name="Load">
  <gen if="cos(Month / 2) > 0.5"  type="text" value="peak"/>
  <gen if="cos(Month / 2) < -0.5" type="text" value="trough"/>
  <gen                            type="text" value="normal"/>
</sequence>
<sequence name="Tier">
  <gen if="pow(2, Month) > 100" type="text" value="large"/>
  <gen                          type="text" value="small"/>
</sequence>
```

`tdcv2 seasonal.tdc`

```
1 peak small
2 peak small
3 normal small
4 normal small
5 trough small
6 trough small
7 trough large
8 trough large
```

Ese archivo se pasó por las cinco implementaciones y todas produjeron esos mismos bytes.

De calcularlas en vez de tomarlas prestadas se siguen dos cosas. `pow` redondea una sola vez, al
final, así que una respuesta entera sale entera: `pow(10, 3)` es exactamente 1000 y no
999.9999999999998, y `pow(100, 0.5)` es exactamente 10 — una configuración que compare contra un
número redondo lo habría notado.
Y las funciones circulares toman **radianes**, sin variante en grados: un convenio, dicho una
sola vez.

### El par que existe porque la resta pierde cosas

`expm1` y `log1p` no son atajos para `exp(x) - 1` ni `log(1 + x)`. Son esas expresiones
calculadas de modo que la respuesta sobreviva:

`cerca de cero, las definiciones no devuelven nada`

```
expm1(1e-20)   1e-20        exp(1e-20) - 1     0
log1p(1e-20)   1e-20        log(1 + 1e-20)     0
```

La segunda columna no es un error de redondeo: es la respuesta entera, desaparecida. `1 + 1e-20`
ES 1 como double, así que el logaritmo nunca llega a ver el argumento; y `exp(1e-20)` es 1,0000…,
de modo que la resta cancela todas las cifras que importaban. `asinh` y `atanh` están construidas
sobre `log1p` por la misma razón.

`hypot` evita el problema simétrico en el otro extremo: `sqrt(x² + y²)` desborda a infinito para
x = 10²⁰⁰, aunque la respuesta es perfectamente representable. Y `log2` separa el exponente antes
de tomar ningún logaritmo, así que `log2(8)` es 3 y no 2,9999999999999996.

### El único lugar donde no se cumplen los 4 ulp

Entre dos enteros negativos, `lgamma` y `digamma` cruzan el cero en puntos que no son doubles. Para
los pocos doubles más cercanos a un punto así la respuesta es menor que 10⁻¹³, y es correcta hasta
unos 10⁻²⁸ en vez de hasta 4 ulp. Los ceros de `lgamma` en 1 y en 2 salen exactamente cero.

## Lo que falta a propósito

**La matemática que un generador de datos no tiene por qué cargar.** `besselj`, `bessely`,
`airy`, `elliptic_k`, `elliptic_e` y `polygamma` se rechazan por nombre:

`tdcv2 check seasonal.tdc`

```
error[TDC257]: besselj() is not available yet in an if expression
```

Fíjese en lo que NO dice: «¿quiso decir `beta`?». La distancia de edición habría ofrecido justo
eso, y las dos nombran funciones completamente distintas. Un nombre de esta lista recibe la razón,
no una conjetura.

Cada una de ellas es un proyecto y no una función, y ninguna ha pertenecido nunca de verdad a
un predicado de fila. Se quedan en la lista para que quien alcance una reciba una respuesta y
no «función desconocida».

**Bucles y recursión.** El motor se elige a partir de la configuración antes de generar una
fila, [`preflight()`](../guides/large-outputs.md#top) estima la memoria antes de la corrida, y
`--jobs` reparte las filas entre workers. Los tres necesitan saber el trabajo por fila sin
hacerlo. Un bucle rompe los tres, y aquello para lo que se busca un bucle — «¿esta fila es
par?» — es `%`.

**Operadores de bits.** `_count & 1` es `_count % 2` escrito para una máquina. Se analizan,
para que el mensaje pueda nombrarlos, y luego se rechazan.

## Cuando una expresión no alcanza

Una [secuencia `<compute>`](compute.md#top) tiene división entera, restos, cirugía de cadenas,
codificaciones y dígitos de control. Produce un valor como cualquier otra secuencia, y `if=`
compara ese valor:

```xml
<sequence name="Checksum">
  <compute><result><mod><to_number><field name="Account"/></to_number><int v="97"/></mod></result></compute>
</sequence>
<sequence name="Flag">
  <gen if="Checksum == 0" type="text" value="divisible"/>
  <gen type="text" value="."/>
</sequence>
```

## La configuración tiene forma de XML, pero no es XML

TDC no expande entidades, así que `&lt;` son cuatro caracteres literales y no `<`. Escriba el
carácter directamente:

```xml
<gen if="Weight > 20" .../>      <!-- sí -->
<gen if="Weight &gt; 20" .../>   <!-- no: TDC100, la entidad son cuatro caracteres -->
```

---

← Anterior: [Códigos de error](./errors.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Comparación y verdad](./comparison.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/reference/expressions)**
