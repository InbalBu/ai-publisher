import { forwardRef, useEffect, useImperativeHandle, useState } from 'react'
import type { KeyboardEvent, MouseEvent } from 'react'
import { EditorContent, useEditor } from '@tiptap/react'
import StarterKit from '@tiptap/starter-kit'
import Link from '@tiptap/extension-link'
import Placeholder from '@tiptap/extension-placeholder'
import CharacterCount from '@tiptap/extension-character-count'
import { Box, Button, IconButton, Popover, Stack, TextField, ToggleButton, ToggleButtonGroup, Tooltip } from '@mui/material'
import FormatBoldIcon from '@mui/icons-material/FormatBold'
import FormatItalicIcon from '@mui/icons-material/FormatItalic'
import LooksOneIcon from '@mui/icons-material/LooksOne'
import LooksTwoIcon from '@mui/icons-material/LooksTwo'
import Looks3Icon from '@mui/icons-material/Looks3'
import FormatListBulletedIcon from '@mui/icons-material/FormatListBulleted'
import FormatListNumberedIcon from '@mui/icons-material/FormatListNumbered'
import LinkIcon from '@mui/icons-material/Link'
import LinkOffIcon from '@mui/icons-material/LinkOff'
import UndoIcon from '@mui/icons-material/Undo'
import RedoIcon from '@mui/icons-material/Redo'
import './RichTextEditor.css'

export interface RichTextEditorHandle {
  /** Replaces the editor's content wholesale - used for draft restore and resetting the form, never for normal typing. */
  setContent: (html: string) => void
}

interface RichTextEditorProps {
  onChange: (html: string, plainText: string) => void
  placeholder: string
  /** Enforced by CharacterCount on the editor's own plain text, same as the server's limit on RawText's plain-text length. */
  maxLength: number
  /**
   * Content the editor is created with (e.g. a restored draft). Only read once,
   * at creation - the caller must remount (change key) to load different content
   * later, rather than relying on this prop updating reactively.
   */
  initialContent?: string
}

/**
 * The rich-text replacement for the old plain textarea: real paragraphs,
 * headings, bold/italic, links and lists, instead of one block of text split
 * on blank lines. Content is reported out as HTML (what gets published) and
 * plain text (for the live character/word counts, which must match what the
 * server actually validates against).
 */
const RichTextEditor = forwardRef<RichTextEditorHandle, RichTextEditorProps>(
  ({ onChange, placeholder, maxLength, initialContent }, ref) => {
    const [linkAnchor, setLinkAnchor] = useState<HTMLElement | null>(null)
    const [linkUrl, setLinkUrl] = useState('')

    const editor = useEditor(
      {
        extensions: [
          StarterKit.configure({
            heading: { levels: [1, 2, 3] },
            blockquote: false,
            codeBlock: false,
            code: false,
            horizontalRule: false,
            strike: false,
          }),
          Link.configure({
            openOnClick: false,
            autolink: true,
            linkOnPaste: true,
          }),
          Placeholder.configure({ placeholder }),
          CharacterCount.configure({ limit: maxLength }),
        ],
        content: initialContent ?? '',
        editorProps: {
          attributes: { dir: 'rtl', class: 'rte-content' },
        },
        onUpdate: ({ editor: instance }) => {
          onChange(instance.getHTML(), instance.getText())
        },
        // Avoids a duplicate editor instance under StrictMode's double-invoked effects; this app is client-only anyway.
        immediatelyRender: false,
      },
      [],
    )

    useEffect(() => {
      // Editor creation (immediatelyRender: false) happens in its own effect,
      // one render after this component mounts - onUpdate never fires for the
      // initial content, so the caller's html/plainText state (counters,
      // submit gating) would otherwise stay stale at '' even when restored
      // draft content is actually on screen.
      if (editor) {
        onChange(editor.getHTML(), editor.getText())
      }
      // eslint-disable-next-line react-hooks/exhaustive-deps
    }, [editor])

    useImperativeHandle(
      ref,
      () => ({
        setContent: (html: string) => {
          editor?.commands.setContent(html, { emitUpdate: true })
        },
      }),
      [editor],
    )

    if (!editor) {
      return null
    }

    function openLinkPopover(e: MouseEvent<HTMLElement>) {
      const existing = editor!.getAttributes('link').href as string | undefined
      setLinkUrl(existing ?? '')
      setLinkAnchor(e.currentTarget)
    }

    function applyLink() {
      const url = linkUrl.trim()
      if (url.length === 0) {
        editor!.chain().focus().unsetLink().run()
      } else if (editor!.state.selection.empty) {
        editor!.chain().focus().insertContent(`<a href="${url}">${url}</a>`).run()
      } else {
        editor!.chain().focus().extendMarkRange('link').setLink({ href: url }).run()
      }
      setLinkAnchor(null)
    }

    function handleLinkKeyDown(e: KeyboardEvent<HTMLInputElement>) {
      if (e.key === 'Enter') {
        e.preventDefault()
        applyLink()
      }
    }

    return (
      <Box>
        <Stack direction="row" spacing={0.75} sx={{ flexWrap: 'wrap', mb: 1, rowGap: 0.75 }}>
          <ToggleButtonGroup size="small">
            <ToggleButton value="bold" selected={editor.isActive('bold')} onClick={() => editor.chain().focus().toggleBold().run()}>
              <FormatBoldIcon fontSize="small" />
            </ToggleButton>
            <ToggleButton value="italic" selected={editor.isActive('italic')} onClick={() => editor.chain().focus().toggleItalic().run()}>
              <FormatItalicIcon fontSize="small" />
            </ToggleButton>
          </ToggleButtonGroup>

          <ToggleButtonGroup size="small">
            <ToggleButton
              value="h1"
              selected={editor.isActive('heading', { level: 1 })}
              onClick={() => editor.chain().focus().toggleHeading({ level: 1 }).run()}
            >
              <LooksOneIcon fontSize="small" />
            </ToggleButton>
            <ToggleButton
              value="h2"
              selected={editor.isActive('heading', { level: 2 })}
              onClick={() => editor.chain().focus().toggleHeading({ level: 2 }).run()}
            >
              <LooksTwoIcon fontSize="small" />
            </ToggleButton>
            <ToggleButton
              value="h3"
              selected={editor.isActive('heading', { level: 3 })}
              onClick={() => editor.chain().focus().toggleHeading({ level: 3 }).run()}
            >
              <Looks3Icon fontSize="small" />
            </ToggleButton>
          </ToggleButtonGroup>

          <ToggleButtonGroup size="small">
            <ToggleButton
              value="bulletList"
              selected={editor.isActive('bulletList')}
              onClick={() => editor.chain().focus().toggleBulletList().run()}
            >
              <FormatListBulletedIcon fontSize="small" />
            </ToggleButton>
            <ToggleButton
              value="orderedList"
              selected={editor.isActive('orderedList')}
              onClick={() => editor.chain().focus().toggleOrderedList().run()}
            >
              <FormatListNumberedIcon fontSize="small" />
            </ToggleButton>
          </ToggleButtonGroup>

          <Tooltip title="הוספת קישור">
            <IconButton size="small" onClick={openLinkPopover} color={editor.isActive('link') ? 'primary' : 'default'}>
              <LinkIcon fontSize="small" />
            </IconButton>
          </Tooltip>
          {editor.isActive('link') && (
            <Tooltip title="הסרת קישור">
              <IconButton size="small" onClick={() => editor.chain().focus().unsetLink().run()}>
                <LinkOffIcon fontSize="small" />
              </IconButton>
            </Tooltip>
          )}

          <Tooltip title="ביטול">
            <span>
              <IconButton size="small" disabled={!editor.can().undo()} onClick={() => editor.chain().focus().undo().run()}>
                <UndoIcon fontSize="small" />
              </IconButton>
            </span>
          </Tooltip>
          <Tooltip title="ביצוע שוב">
            <span>
              <IconButton size="small" disabled={!editor.can().redo()} onClick={() => editor.chain().focus().redo().run()}>
                <RedoIcon fontSize="small" />
              </IconButton>
            </span>
          </Tooltip>
        </Stack>

        <Popover
          open={Boolean(linkAnchor)}
          anchorEl={linkAnchor}
          onClose={() => setLinkAnchor(null)}
          anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
        >
          <Stack direction="row" spacing={1} sx={{ p: 1.5, alignItems: 'center' }}>
            <TextField
              size="small"
              autoFocus
              placeholder="https://..."
              value={linkUrl}
              onChange={(e) => setLinkUrl(e.target.value)}
              onKeyDown={handleLinkKeyDown}
            />
            <Button size="small" variant="contained" onClick={applyLink}>
              הוספה
            </Button>
          </Stack>
        </Popover>

        <Box className="rte-wrapper">
          <EditorContent editor={editor} />
        </Box>
      </Box>
    )
  },
)

RichTextEditor.displayName = 'RichTextEditor'

export default RichTextEditor
