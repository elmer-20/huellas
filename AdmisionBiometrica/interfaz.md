Quiero que diseñes y desarrolles las interfaces de una aplicación de escritorio profesional usando **WPF + C#**, con una apariencia moderna, elegante y de nivel empresarial.

### OBJETIVO

La aplicación debe sentirse como un software profesional actual, no como una aplicación WPF antigua. Quiero una interfaz visualmente atractiva, limpia, moderna y fácil de usar.

### ESTILO VISUAL

* Diseño moderno tipo SaaS / Enterprise.
* Minimalista pero visualmente completo.
* Buena jerarquía visual.
* Bordes redondeados.
* Sombras suaves.
* Espaciado consistente.
* Iconos modernos.
* Tipografía limpia y profesional.
* Animaciones sutiles en botones, menús, paneles y transiciones.
* Evitar completamente el aspecto clásico de WPF.
* No usar controles con apariencia predeterminada de Windows.
* No hacer todas las pantallas iguales: cada pantalla debe tener una composición apropiada para su función.

### ESTRUCTURA PRINCIPAL

Crear un Layout general con:

1. Sidebar lateral

   * Logo/nombre de la aplicación.
   * Menú principal con iconos.
   * Elemento seleccionado claramente resaltado.
   * Submenús cuando sea necesario.
   * Botón para contraer/expandir el sidebar.
   * Perfil del usuario en la parte inferior.

2. TopBar

   * Título de la sección actual.
   * Breadcrumb cuando corresponda.
   * Buscador.
   * Notificaciones.
   * Avatar y nombre del usuario.
   * Acciones rápidas.

3. Área principal

   * Contenido organizado mediante Cards, tablas, formularios y paneles.
   * Aprovechar correctamente el espacio disponible.
   * Diseño responsive dentro de las posibilidades de WPF.

### COMPONENTES

Crear componentes reutilizables para:

* Botones primarios, secundarios y de peligro.
* TextBox moderno.
* ComboBox moderno.
* DatePicker moderno.
* CheckBox y RadioButton.
* Cards.
* DataGrid moderno.
* Badges de estados.
* Dialog/Modal.
* Toast notifications.
* Loading indicators.
* Tabs.
* Pagination.
* SearchBox.
* User profile.
* Empty states.
* Confirm dialogs.

### DASHBOARD

Crear un Dashboard atractivo con:

* Tarjetas de estadísticas.
* Indicadores de crecimiento o variación.
* Gráficos.
* Actividad reciente.
* Resumen de información importante.
* Acciones rápidas.
* Tablas/resúmenes cuando sea necesario.

Las tarjetas no deben ser simples rectángulos con texto. Utilizar iconos, jerarquía tipográfica, indicadores y buena distribución visual.

### TABLAS

Las tablas deben verse modernas:

* Encabezados claros.
* Filas con buen espaciado.
* Hover.
* Estados mediante badges.
* Acciones mediante iconos.
* Menú de acciones por registro.
* Búsqueda.
* Filtros.
* Ordenamiento.
* Paginación.
* Estados vacíos.
* Loading state.

### FORMULARIOS

Los formularios deben tener:

* Labels claros.
* Placeholders útiles.
* Validaciones visuales.
* Mensajes de error.
* Agrupación lógica de campos.
* Secciones mediante Cards.
* Botones de acción claramente diferenciados.

### COLORES

Utilizar una paleta profesional y coherente. Preferentemente:

* Fondo general claro.
* Sidebar oscuro o elegante.
* Color primario azul moderno.
* Colores diferenciados para success, warning, danger e info.
* No abusar de colores.
* Mantener suficiente contraste y accesibilidad.

### DARK MODE

Preparar la arquitectura visual para soportar:

* Light Mode.
* Dark Mode.

El cambio de tema debe afectar todos los componentes de manera consistente.

### WPF / C#

Implementar correctamente:

* MVVM.
* Styles.
* ControlTemplates.
* DataTemplates.
* Resources.
* ResourceDictionary.
* Commands.
* Binding.
* Validación.
* Componentes reutilizables.

No quiero estilos repetidos directamente en cada ventana. Crear un sistema de diseño reutilizable.

### ANIMACIONES

Agregar animaciones sutiles:

* Hover.
* Press.
* Sidebar expand/collapse.
* Aparición de dialogs.
* Cambio de páginas.
* Loading.
* Cambios de estado.

Las animaciones deben ser rápidas y profesionales, nunca exageradas.

### IMPORTANTE

No generes una interfaz genérica.

Antes de implementar cada pantalla, piensa en:

* Qué información es más importante.
* Qué acciones realizará el usuario.
* Cómo reducir la cantidad de clics.
* Cómo organizar visualmente la información.
* Qué componentes son adecuados para cada caso.

Cada pantalla debe tener una composición visual propia, manteniendo el mismo Design System.

### RESULTADO ESPERADO

Quiero una aplicación que visualmente pueda compararse con aplicaciones modernas desarrolladas con:

* Material Design.
* Fluent Design.
* aplicaciones SaaS modernas.
* dashboards empresariales actuales.

Debe verse como un producto terminado y profesional, no como un prototipo.

Primero crea el **Design System completo** y el Layout principal. Después implementa las pantallas utilizando esos componentes reutilizables.
