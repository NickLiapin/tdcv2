<a name="top"></a>

[English](../../pools/per-row.md#top) · [Русский](../../ru/pools/per-row.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/pools/per-row)**

← Anterior: [Enlazar pools entre sí](./linking.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Un pool para un grupo de filas](./per-group.md#top) →

---

# Un pool para cada fila

Un pedido tiene líneas, un paciente tiene visitas, un cliente tiene direcciones. Cada uno de
ellos es un **registro dueño de una lista de registros**, y cada registro de la lista tiene
varios campos: un producto, una cantidad y un precio; una fecha, un médico y un diagnóstico.

Un [pool](overview.md#top) ya construye registros así: sus miembros toman datos de otros pools,
calculan fórmulas, recorren fechas. Pero un pool normal se construye **una vez para toda la
ejecución**, con un número fijo de miembros. `per="row"` construye el pool de nuevo **para cada
fila**, con el número de miembros de esa fila, y el resultado es de esa fila.

```xml
<env count="4" seed="demo" local="en">
  <pool name="Products" count="5">
    <sequence name="sku" uniq="true"><gen type="regex" value="SKU-[0-9]{4}"/></sequence>
    <sequence name="price"><gen type="number" value="10..99"/></sequence>
  </pool>
  <sequence name="Id"><gen type="increment" value="1"/></sequence>
  <sequence name="Size"><gen type="number" value="1..3"/></sequence>
  <pool name="Lines" per="row" count="Size">
    <sequence name="product" uniq="true"><gen type="pool" value="Products"/></sequence>
    <sequence name="qty"><gen type="number" value="1..5"/></sequence>
    <sequence name="total"><gen type="formula" expr="qty * product.price"/></sequence>
  </pool>
  <sequence name="OrderTotal"><gen type="formula" expr="sum(Lines.total)"/></sequence>
</env>
<block>
  <line><data>INSERT INTO orders VALUES (${{Id}}, ${{OrderTotal}});</data></line>
  <line each="Lines"><data>INSERT INTO order_lines VALUES (${{_item_id}}, ${{Id}}, '${{Lines.product.sku}}', ${{Lines.qty}}, ${{Lines.total}});</data></line>
</block>
```

`tdcv2 orders.tdc`

```
INSERT INTO orders VALUES (1, 714);
INSERT INTO order_lines VALUES (1, 1, 'SKU-3945', 3, 219);
INSERT INTO order_lines VALUES (2, 1, 'SKU-3751', 5, 495);
INSERT INTO orders VALUES (2, 146);
INSERT INTO order_lines VALUES (4, 2, 'SKU-3945', 2, 146);
INSERT INTO orders VALUES (3, 249);
INSERT INTO order_lines VALUES (7, 3, 'SKU-3751', 1, 99);
INSERT INTO order_lines VALUES (8, 3, 'SKU-7400', 1, 77);
INSERT INTO order_lines VALUES (9, 3, 'SKU-3945', 1, 73);
INSERT INTO orders VALUES (4, 500);
INSERT INTO order_lines VALUES (10, 4, 'SKU-3945', 5, 365);
INSERT INTO order_lines VALUES (11, 4, 'SKU-3751', 1, 99);
INSERT INTO order_lines VALUES (12, 4, 'SKU-9432', 2, 36);
```

Cada pedido tiene tantas líneas como dice su `Size`. Cada línea toma un producto del catálogo,
y su precio es el de ese producto en todos los pedidos. Ningún pedido repite un producto. El
total del pedido es la suma de sus propias líneas.

## Cuántos miembros: `count`

| Se escribe     | Cada fila recibe                                                      |
| :------------- | :-------------------------------------------------------------------- |
| `count="3"`    | tres miembros                                                         |
| `count="0..3"` | de cero a tres, sorteado por fila, ambos extremos incluidos           |
| `count="Size"` | el número entero de la columna `Size` de la fila, declarada encima del pool |

Cero es un tamaño como cualquier otro: un pedido sin líneas, un cliente sin dirección. Un `each`
sobre el pool no imprime nada para esa fila.

El número de una columna tiene que ser un entero de 0 a 10 000 en cada fila. Una celda vacía,
que pueden dejar `missing=` o `parent=`, cuenta como cero. Cualquier otro valor detiene la
ejecución con una línea que nombra el pool, la fila y la columna.

## Qué puede leer un miembro

Dentro del pool funciona todo lo que permite un
[pool normal](overview.md#un-pool-es-un-env-en-miniatura), con el mismo sentido, sobre los
miembros de **esta fila**:

- un `<mix>` reparte por sus proporciones los miembros de esta fila;
- `uniq` hace distintos entre sí a los miembros de esta fila;
- `running` acumula sobre los miembros de esta fila y vuelve a empezar en la siguiente.

Un miembro también puede tomar datos de un pool declarado encima, como hace `product`. Además
puede leer una **columna de su propia fila** declarada encima del pool. En este ejemplo cada
visita cae de uno a tres días después del ingreso de su propio paciente:

```xml
<env count="3" seed="demo" local="en">
  <sequence name="Admitted"><gen type="date" from="2026-01-01" to="2026-03-31" format="DD.MM.YYYY"/></sequence>
  <pool name="Visits" per="row" count="1..2">
    <sequence name="at"><gen type="date" of="Admitted" plus="1..3d" format="YYYY-MM-DD"/></sequence>
  </pool>
</env>
<block>
  <line><data>${{Admitted}} -> ${{Visits.at}}</data></line>
</block>
```

`tdcv2 visits.tdc`

```
20.01.2026 -> 2026-01-22
27.03.2026 -> 2026-03-29
20.02.2026 -> 2026-02-21
```

Un nombre dentro del pool es uno de sus campos o una columna de la fila, nunca las dos cosas. Un
campo que se llama como una columna de la fila se rechaza (`TDC320`).

> [!NOTE]
> **Proporciones en un pool pequeño**
>
> `percent=` dentro de un pool por fila reparte los dos a cuatro miembros de UNA fila, no todas
> las líneas de la ejecución. Para «el 30% de todas las líneas lleva descuento», ponga la
> proporción en el catálogo o en una columna de la fila.

## Cómo lee la fila su pool

- **`<line each="Lines">`** y **`<group each="Lines">`** imprimen una línea por cada miembro de
  la fila actual. Dentro, `${{Lines.qty}}` es el valor de ese miembro. Las posiciones
  `Lines._item`, `Lines._first` y `Lines._last` cuentan las líneas impresas, y el `if=` se
  pregunta a cada miembro.
- **`${{Lines.qty}}`** fuera de un `each` es la lista de ese campo sobre los miembros de la
  fila, unida con comas, como se imprime una celda con
  [`repeat=`](../constructs/multiple-values.md#top).
- **`${{Lines._length}}`** es cuántos miembros tiene la fila.
- **Las funciones de listas la leen como lista.** `sum(Lines.total)`, `count(Lines.qty)`,
  `max(Lines.qty)` y `at(Lines.qty, 0)` reciben los valores de los miembros, sin `split()`.
  Un valor con una coma dentro, una calle como `Main St, 5`, sigue siendo un solo elemento. El
  pool mismo no es una lista: `count(Lines)` es un error (`TDC215`); escriba `Lines._length`.

`_item_id` en un `each` sobre el pool es único en toda la ejecución. Cada fila recibe un bloque
del tamaño del mayor número posible de miembros (3 con `count="1..3"`), así que las claves suben
con huecos donde una fila tiene menos.

Un campo que **puede ser** una lista en al menos un miembro (`repeat=` dentro del pool) se lee
dentro de un `each` sobre el pool. Fuera de él sería una lista de listas, y eso se rechaza
(`TDC321`).

## Sin repetir: `uniq` en una referencia

`uniq="true"` en una `<sequence>` que contiene un `<gen type="pool">`, como en `product` arriba,
toma los registros **sin reposición**: aquí ningún pedido tiene dos veces el mismo producto. En un
pool normal funciona
igual: cuatro médicos en cuatro consultas distintas. Una fila que pide más registros distintos de
los que tiene el pool referenciado detiene la ejecución con el pool, la fila y los dos números.
`uniq=` y `filter=` no se combinan en una misma referencia (`TDC218`).

## En Parquet

`${{Lines.qty}}` como columna con nombre es una **lista** del tipo del campo, escrita desde
los propios miembros: `[5,7]`, y `[]` para una fila sin miembros.

## Reglas

- `per=` admite `row` (`TDC317`). Sin él, un pool se construye una vez para la ejecución. Una tabla
  compartida por un grupo de filas es [`per="Day"` o `renew=`](per-group.md#top).
- `count=` es un número, un rango o una columna declarada encima, de 0 a 10 000 (`TDC318`).
- De un pool por fila no se sortea: no hay un único miembro que un `<gen type="pool">` pueda
  tomar (`TDC319`). Lea sus campos, su `_length`, o imprímalo con `each`.
- El pool de cada fila sale de una semilla propia: la de la ejecución, el nombre del pool y el
  número de fila. Añadir un pool por fila no mueve ninguna otra columna. Una fila se puede
  construir sin las anteriores, así que el motor de streaming y `--jobs` dan los mismos bytes.
- Un pool por fila vive una fila. Lo que escribe una fila no lo ve la siguiente.

---

← Anterior: [Enlazar pools entre sí](./linking.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Un pool para un grupo de filas](./per-group.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/pools/per-row)**
