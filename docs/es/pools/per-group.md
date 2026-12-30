<a name="top"></a>

[English](../../pools/per-group.md#top) · [Русский](../../ru/pools/per-group.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/pools/per-group)**

← Anterior: [Un pool para cada fila](./per-row.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Visión general](../constructs/overview.md#top) →

---

# Un pool para un grupo de filas

Un [pool por fila](per-row.md#top) pertenece a una fila. Algunas listas pertenecen en cambio a un
grupo de filas: los médicos de guardia de un día, el stock en el estante hasta la próxima
entrega. Cada paciente atendido el lunes lo atiende uno de los médicos del lunes, y cada venta
hasta la próxima entrega sale del mismo estante.

`per="Day"` y `renew=` construyen una tabla para un grupo así y se la dan a cada fila del grupo.
Una fila toma un miembro de ella como de cualquier [pool](overview.md#top), y lee o imprime la tabla
entera como la de un pool por fila.

## Una tabla por valor: `per="Day"`

```xml
<env count="6" seed="clinic" local="en">
  <pool name="Doctors" count="6">
    <sequence name="name"><gen type="template" value="person.lastName"/></sequence>
  </pool>
  <sequence name="Day"><gen type="text" value="Mon,Tue,Wed" order="sequential"/></sequence>
  <pool name="OnDuty" per="Day" count="2">
    <sequence name="doctor" uniq="true"><gen type="pool" value="Doctors"/></sequence>
  </pool>
  <sequence name="SeenBy"><gen type="pool" value="OnDuty"/></sequence>
</env>
<block>
  <line><data>${{_count}} ${{Day}}: on duty ${{OnDuty.doctor.name}}, seen by ${{SeenBy.doctor.name}}</data></line>
</block>
```

`tdcv2 duty.tdc`

```
1 Mon: on duty Cole,Nguyen, seen by Nguyen
2 Tue: on duty Ho,Nguyen, seen by Nguyen
3 Wed: on duty Carr,Walker, seen by Walker
4 Mon: on duty Cole,Nguyen, seen by Nguyen
5 Tue: on duty Ho,Nguyen, seen by Ho
6 Wed: on duty Carr,Walker, seen by Walker
```

`per="Day"` nombra una columna declarada encima del pool. Todas las filas con el mismo Day
reciben la misma tabla, estén donde estén en la ejecución: las filas 1 y 4 son lunes, y en ambas
están de guardia Cole y Nguyen. `SeenBy` toma uno de los médicos del día de su fila.

Una fila con Day en blanco, que [`missing=`](../guides/missing-data.md#top) o `parent=` pueden
dejar, no pertenece a ningún grupo: no lee nada del pool.

## Una tabla nueva cuando pasa algo: `renew=`

```xml
<env count="8" seed="shop" local="en">
  <sequence name="Event"><gen type="text" value="restock,sale,sale,sale,restock,sale,sale,sale" order="sequential"/></sequence>
  <sequence name="Delivered"><gen type="number" value="2..3"/></sequence>
  <pool name="Shelf" renew="Event == 'restock'" count="Delivered">
    <sequence name="sku" uniq="true"><gen type="regex" value="SKU-[0-9]{3}"/></sequence>
  </pool>
  <sequence name="Sold"><gen type="pool" value="Shelf"/></sequence>
</env>
<block>
  <line each="Shelf" if="Shelf._renewed"><data>  on the shelf: ${{Shelf.sku}}</data></line>
  <line><data>${{_count}} ${{Event}}: sold ${{Sold.sku}}</data></line>
</block>
```

`tdcv2 shelf.tdc`

```
  on the shelf: SKU-049
  on the shelf: SKU-842
1 restock: sold SKU-049
2 sale: sold SKU-842
3 sale: sold SKU-049
4 sale: sold SKU-842
  on the shelf: SKU-138
  on the shelf: SKU-418
5 restock: sold SKU-418
6 sale: sold SKU-418
7 sale: sold SKU-418
8 sale: sold SKU-138
```

`renew=` lleva una condición, escrita como un [`if=`](../constructs/conditional-output.md#top). La
primera fila siempre empieza un grupo, y también cada fila donde se cumple la condición. Las
filas siguientes comparten su tabla hasta la próxima fila así. Aquí las filas 1 a 4 venden de una
entrega y las filas 5 a 8 de la siguiente.

## Leer el pool desde la fila

- **`<gen type="pool" value="OnDuty"/>`** toma un miembro del grupo de la fila, como de
  cualquier pool. [`filter=`](filter.md#top) elige solo entre los miembros de ese grupo.
- **`<line each="Shelf">`**, **`${{Shelf.sku}}`** y **`${{Shelf._length}}`** leen la tabla
  del grupo como un [pool por fila](per-row.md#cómo-lee-la-fila-su-pool) lee la suya.
- **`${{Shelf._renewed}}`** es `true` en una fila que empieza un grupo nuevo: la primera fila
  con grupo, y cada fila cuyo grupo difiere del de la fila anterior. `<line each="Shelf"
  if="Shelf._renewed">` imprime la tabla de un grupo una sola vez, en su primera fila.

## Qué puede leer un miembro

- Con `per="Day"`, un miembro lee la columna `Day` y nada más de la fila. Las filas de un día
  comparten la tabla y difieren en todas las demás columnas.
- Un miembro que mide una fecha desde `Day` mide desde lo que `Day` imprime. Con
  `format="YYYY-MM-DD"` es la medianoche, aunque la columna haya sacado también una hora; con
  `format="YYYY-MM"` es el primer día del mes. Esto vale para cualquier `Day`: una plantilla, un
  campo de otro pool o ramas `if=` con formatos propios. Un formato sin el año, como `DD.MM`, no
  nombra una fecha concreta y se rechaza: lo hace `check` (`TDC240`), o la ejecución cuando solo
  ella conoce el formato.
- Con `renew=`, un miembro lee cada columna declarada encima del pool, tal como está en la
  primera fila del grupo. `count=` puede nombrar una columna así: aquí `Delivered` de la fila de
  la entrega le da tamaño.

## Reglas

- `per=` admite `row`, o una columna declarada encima del pool (`TDC317`).
- `count=` es un número o un rango. Con `per="Day"` el rango se sortea una vez por valor, así
  que cada lunes tiene el mismo número de miembros; una columna no se admite ahí, porque las
  filas de un día no tienen por qué coincidir en ella (`TDC318`). Con `renew=` también puede
  nombrar una columna declarada encima, leída en la primera fila del grupo.
- `per=` y `renew=` no se escriben juntos (`TDC322`), y `renew=` necesita una condición
  (`TDC323`). La condición lee solo columnas declaradas encima del pool (`TDC308`), porque decide
  qué tabla recibe una fila.
- De un pool de grupo toma una columna declarada debajo de él (`TDC324`), no un miembro de otro
  pool (`TDC319`) ni un miembro de un `<uniq>` o `<distinct>` (`TDC325`): esos comparan
  miembros de una sola tabla, y un pool de grupo tiene una por grupo.
- Cada tabla sale de una semilla propia: la semilla de la ejecución con el nombre del pool y el
  valor de `Day`, o la fila en que empezó su grupo. Una fila encuentra su grupo sin construir los
  grupos anteriores, así que el motor de streaming y `--jobs` producen los mismos bytes.

---

← Anterior: [Un pool para cada fila](./per-row.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Visión general](../constructs/overview.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/pools/per-group)**
